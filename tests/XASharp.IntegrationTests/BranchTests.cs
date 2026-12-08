using System.Data;
using System.Diagnostics;
using Dapper;
using Microsoft.EntityFrameworkCore;
using Microsoft.Data.SqlClient;
using XASharp.SqlServer.Xa;
using Xunit;

namespace XASharp.IntegrationTests;

public class XaFactAttribute : FactAttribute
{
    internal static string? ConfigurationSkip => Environment.GetEnvironmentVariable("SQLCLIENT_XA_TESTS") == "1"
        ? null : "Set SQLCLIENT_XA_TESTS=1 and configure the dedicated SqlClientXaTest database.";

    public XaFactAttribute() => Skip = ConfigurationSkip;
}

public sealed class XaTheoryAttribute : TheoryAttribute
{
    public XaTheoryAttribute() => Skip = XaFactAttribute.ConfigurationSkip;
}

public sealed class BranchTests
{
    internal static string ConnectionString
    {
        get
        {
            var value = Environment.GetEnvironmentVariable("SQLCLIENT_XA_TEST_CONNECTION");
            var settings = new SqlConnectionStringBuilder(value);
            if (!string.Equals(settings.InitialCatalog, "SqlClientXaTest", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Opted-in tests require SQLCLIENT_XA_TEST_CONNECTION with Database=SqlClientXaTest.");
            settings.Enlist = false;
            return settings.ConnectionString;
        }
    }

    [XaFact]
    public void RollbackUndoesEnlistedWrite() => RunBranch(rollback: true, prepare: false);

    [XaFact]
    public void OnePhaseCommitPersistsEnlistedWrite() => RunBranch(rollback: false, prepare: false);

    [XaFact]
    public void FreshControlRecoversAndCommitsPreparedWrite() => RunBranch(rollback: false, prepare: true);

    [XaFact]
    public void FreshControlRecoversAndRollsBackPreparedWrite() => RunBranch(rollback: true, prepare: true);

    private static void RunBranch(bool rollback, bool prepare)
    {
        var cs = ConnectionString;
        var xid = XaXid.Create();
        var marker = Guid.NewGuid();
        using var observer = new SqlConnection(cs);
        observer.Open();
        using (var rm = XaResource.Open(cs))
        {
            var data = rm.Start(xid);
            Assert.NotEqual(observer.ClientConnectionId, data.ClientConnectionId);
            using (var write = Command(data, "INSERT INTO dbo.SqlClientXaProbe (Id) VALUES (@id)", marker))
                Assert.Equal(1, write.ExecuteNonQuery());
            Assert.Equal(XaVote.Ok, rm.End());
            Assert.Equal(ConnectionState.Closed, data.State);
            if (prepare)
                Assert.Equal(XaVote.Ok, rm.Prepare(xid));
            else if (rollback)
                rm.Rollback(xid);
            else
                rm.Commit(xid, onePhase: true);
        }

        if (prepare)
        {
            using var recovery = XaResource.Open(cs);
            Assert.Contains(xid, recovery.Recover());
            if (rollback) recovery.Rollback(xid);
            else recovery.Commit(xid);
            Assert.DoesNotContain(xid, recovery.Recover());
        }
        using var check = Command(observer, "SELECT COUNT(*) FROM dbo.SqlClientXaProbe WHERE Id = @id", marker);
        Assert.Equal(rollback ? 0 : 1, (int)check.ExecuteScalar()!);
        using var cleanup = Command(observer, "DELETE dbo.SqlClientXaProbe WHERE Id = @id", marker);
        cleanup.ExecuteNonQuery();
    }

    [XaFact]
    public async Task CommittedEfCoreSaveChangesPersists()
    {
        var cs = ConnectionString;
        var xid = XaXid.Create();
        var id = Guid.NewGuid();
        using var rm = XaResource.Open(cs);
        var data = rm.Start(xid);
        var options = new DbContextOptionsBuilder<ProbeContext>().UseSqlServer(data).Options;
        await using (var db = new ProbeContext(options))
        {
            db.Database.AutoTransactionBehavior = AutoTransactionBehavior.Never;
            db.Add(new Probe { Id = id });
            Assert.Equal(1, await db.SaveChangesAsync());
        }
        Assert.Equal(XaVote.Ok, rm.End());
        Assert.Equal(XaVote.Ok, rm.Prepare(xid));
        rm.Commit(xid);
        using var observer = new SqlConnection(cs);
        Assert.Equal(1, await observer.ExecuteAsync("DELETE dbo.SqlClientXaProbe WHERE Id = @id", new { id }));
    }

    [XaFact]
    public async Task RollbackUndoesDapperWrite()
    {
        var cs = ConnectionString;
        var xid = XaXid.Create();
        var id = Guid.NewGuid();
        using var rm = XaResource.Open(cs);
        var data = rm.Start(xid);
        Assert.Equal(1, await data.ExecuteAsync("INSERT dbo.SqlClientXaProbe (Id) VALUES (@id)", new { id }));
        Assert.Equal(XaVote.Ok, rm.End());
        rm.Rollback(xid);
        using var observer = new SqlConnection(cs);
        Assert.Equal(0, await observer.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.SqlClientXaProbe WHERE Id = @id", new { id }));
    }

    [XaFact]
    public async Task PreparedBranchSurvivesLossOfClientProcess()
    {
        var cs = ConnectionString;
        var marker = Guid.NewGuid();
        var xid = new XaXid(0x53515841, marker.ToByteArray(), [1]);
        var start = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, UseShellExecute = false };
        start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "XASharp.Samples.BasicXaTransaction.dll"));
        start.ArgumentList.Add("--hold-after-prepare");
        start.ArgumentList.Add(marker.ToString());
        using var child = Process.Start(start) ?? throw new InvalidOperationException("Could not start the XA writer.");
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            string? line;
            do
            {
                line = await child.StandardOutput.ReadLineAsync(deadline.Token);
                Assert.NotNull(line);
            } while (line != $"Prepared {xid}");
        }
        finally
        {
            if (!child.HasExited) child.Kill(entireProcessTree: true);
            await child.WaitForExitAsync();
        }

        using var recovery = XaResource.Open(cs);
        Assert.Contains(xid, recovery.Recover());
        recovery.Commit(xid);
        Assert.DoesNotContain(xid, recovery.Recover());
        using var observer = new SqlConnection(cs);
        Assert.Equal(1, await observer.ExecuteAsync("DELETE dbo.SqlClientXaProbe WHERE Id = @marker", new { marker }));
    }

    [XaFact]
    public void ClosedDataConnectionCanEndWithFailureAndRollback()
    {
        var cs = ConnectionString;
        var xid = XaXid.Create();
        var id = Guid.NewGuid();
        using var rm = XaResource.Open(cs);
        var data = rm.Start(xid);
        data.Execute("INSERT dbo.SqlClientXaProbe (Id) VALUES (@id)", new { id });
        data.Dispose();
        Assert.Throws<InvalidOperationException>(() => rm.End());
        if (rm.End(success: false) != XaVote.ReadOnly) rm.Rollback(xid);
        using var observer = new SqlConnection(cs);
        Assert.Equal(0, observer.ExecuteScalar<int>("SELECT COUNT(*) FROM dbo.SqlClientXaProbe WHERE Id = @id", new { id }));
    }

    [XaFact]
    public void ReusedControlGetsANewPhysicalDataConnection()
    {
        using var rm = XaResource.Open(ConnectionString);
        Guid? previous = null;
        for (var i = 0; i < 2; i++)
        {
            var xid = XaXid.Create();
            var data = rm.Start(xid);
            Assert.NotEqual(previous, data.ClientConnectionId);
            previous = data.ClientConnectionId;
            if (rm.End() != XaVote.ReadOnly) rm.Rollback(xid);
        }
    }

    [XaFact]
    public async Task ConcurrentBranchesHaveIndependentOutcomes()
    {
        var cs = ConnectionString;
        using var first = XaResource.Open(cs);
        using var second = XaResource.Open(cs);
        var xid1 = XaXid.Create();
        var xid2 = XaXid.Create();
        var id1 = Guid.NewGuid();
        var id2 = Guid.NewGuid();
        var d1 = first.Start(xid1);
        var d2 = second.Start(xid2);
        Assert.NotEqual(d1.ClientConnectionId, d2.ClientConnectionId);
        const string insert = "INSERT dbo.SqlClientXaProbe (Id) VALUES (@id)";
        await Task.WhenAll(d1.ExecuteAsync(insert, new { id = id1 }), d2.ExecuteAsync(insert, new { id = id2 }));
        Assert.Equal(XaVote.Ok, first.End());
        Assert.Equal(XaVote.Ok, second.End());
        second.Rollback(xid2);
        first.Commit(xid1, onePhase: true);
        using var observer = new SqlConnection(cs);
        Assert.Equal([id1], (await observer.QueryAsync<Guid>("SELECT Id FROM dbo.SqlClientXaProbe WHERE Id IN (@id1, @id2)", new { id1, id2 })).ToArray());
        await observer.ExecuteAsync("DELETE dbo.SqlClientXaProbe WHERE Id = @id1", new { id1 });
    }

    [XaFact]
    public void OrdinaryPooledConnectionRemainsOutsideActiveBranch()
    {
        var settings = new SqlConnectionStringBuilder(ConnectionString)
        {
            ApplicationName = $"xa-pool-probe-{Guid.NewGuid():N}", Pooling = true, MaxPoolSize = 1
        };
        using var ordinary = new SqlConnection(settings.ConnectionString);
        ordinary.Open();
        var pooledId = ordinary.ClientConnectionId;
        ordinary.Close();
        var xid = XaXid.Create();
        using var rm = XaResource.Open(settings.ConnectionString);
        var data = rm.Start(xid);
        try
        {
            ordinary.Open();
            Assert.Equal(pooledId, ordinary.ClientConnectionId);
            Assert.NotEqual(pooledId, data.ClientConnectionId);
            Assert.Equal(0, ordinary.ExecuteScalar<int>("SELECT XACT_STATE()"));
            Assert.Equal(1, data.ExecuteScalar<int>("SELECT XACT_STATE()"));
        }
        finally
        {
            if (rm.End() != XaVote.ReadOnly) rm.Rollback(xid);
            SqlConnection.ClearPool(ordinary);
        }
    }

    [XaFact]
    public void UnknownBranchReturnsXaError()
    {
        using var rm = XaResource.Open(ConnectionString);
        var xid = XaXid.Create();
        var error = Assert.Throws<XaException>(() => rm.Rollback(xid));
        Assert.Equal(-4, error.Status); // XAER_NOTA
        var forget = Assert.Throws<XaException>(() => rm.Forget(xid));
        Assert.Equal(-4, forget.Status);
        Assert.Equal("forget", forget.Operation);
    }

    private sealed class Probe
    {
        public Guid Id { get; set; }
    }

    private sealed class ProbeContext(DbContextOptions<ProbeContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.Entity<Probe>().ToTable("SqlClientXaProbe", "dbo").HasKey(p => p.Id);
    }

    private static SqlCommand Command(SqlConnection connection, string sql, Guid marker)
    {
        var cmd = new SqlCommand(sql, connection);
        cmd.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = marker;
        return cmd;
    }
}
