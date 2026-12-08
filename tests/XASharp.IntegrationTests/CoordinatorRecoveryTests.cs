using System.Diagnostics;
using Dapper;
using Microsoft.Data.SqlClient;
using Npgsql;
using Microsoft.EntityFrameworkCore;
using XASharp;
using XASharp.PostgreSql;
using XASharp.SqlServer;
using XASharp.SqlServer.Xa;
using Xunit;

namespace XASharp.IntegrationTests;

[Trait("Subject", "TransactionCoordinator")]
public sealed class CoordinatorRecoveryTests
{
    [MixedDatabaseFact]
    public Task CrashBeforeSqlStartReservesRollbackAndRejectsDelayedStart() => CrashAndRecover("before-sql-start", false, 0);

    [MixedDatabaseFact]
    public Task CrashWithUnregisteredSqlMarkerRecoversRollback() => CrashAndRecover("hold-sql-registration", false, 0);

    [MixedDatabaseFact]
    public Task CrashWithLiveBranchesRollsBackBoth() => CrashAndRecover("before-prepare", false, 0);

    [MixedDatabaseFact]
    public Task CrashWithOnePreparedBranchRollsBackBoth() => CrashAndRecover("sql-prepared", false, 0);

    [MixedDatabaseFact]
    public async Task AmbientEfCoreAndPostgresCommitThroughOneCoordinator()
    {
        var sqlString = BranchTests.ConnectionString;
        var pgString = Environment.GetEnvironmentVariable("SQLCLIENT_XA_POSTGRES_CONNECTION")!;
        Assert.Equal("sqlclient_xa_test", new NpgsqlConnectionStringBuilder(pgString).Database);
        var dir = Directory.CreateTempSubdirectory("sqlxa-ef-");
        var marker = Guid.NewGuid();
        using (var owner = new TransactionCoordinator(Path.Combine(dir.FullName, "journal.db"),
            [new SqlServerResource("sql", sqlString), new PostgresResource("pg", pgString)]))
        using (var tx = owner.Begin(TimeSpan.FromMinutes(1)))
        using (tx.Enter())
        {
            Guid physical;
            using (var lease = owner.Rent("sql"))
            {
                physical = ((SqlConnection)lease.Connection).ClientConnectionId;
                var options = new DbContextOptionsBuilder<MarkerContext>().UseSqlServer(lease.Connection).Options;
                await using var db = new MarkerContext(options);
                db.Database.AutoTransactionBehavior = AutoTransactionBehavior.Never;
                db.Add(new Marker { Id = marker });
                Assert.Equal(1, await db.SaveChangesAsync());
            }
            using (var secondLease = owner.Rent("sql"))
                Assert.Equal(physical, ((SqlConnection)secondLease.Connection).ClientConnectionId);
            using (var lease = owner.Rent("pg"))
                await lease.Connection.ExecuteAsync("INSERT INTO public.sqlclient_xa_probe(id) VALUES (@marker)", new { marker });
            tx.Commit();
            Assert.True(owner.GetStatus(tx.Id).Complete);
        }
        using var sql = new SqlConnection(sqlString);
        await using var pg = new NpgsqlConnection(pgString);
        Assert.Equal(1, await sql.ExecuteAsync("DELETE dbo.SqlClientXaProbe WHERE Id=@marker", new { marker }));
        Assert.Equal(1, await pg.ExecuteAsync("DELETE FROM public.sqlclient_xa_probe WHERE id=@marker", new { marker }));
        dir.Delete(recursive: true);
    }

    private sealed class Marker { public Guid Id { get; set; } }
    private sealed class MarkerContext(DbContextOptions<MarkerContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.Entity<Marker>().ToTable("SqlClientXaProbe", "dbo").HasKey(row => row.Id);
    }

    [MixedDatabaseFact]
    public Task CrashAfterAllPreparesUsesPresumedRollback() => CrashAndRecover("all-prepared", false, 0);

    [MixedDatabaseFact]
    public Task CrashAfterDecisionCommitsBoth() => CrashAndRecover("commit-decided", true, 0);

    [MixedDatabaseFact]
    public Task CrashAfterSqlCommitReconcilesFromSqlBranchOutcome() => CrashAndRecover("sql-delivered", true, 0);

    [MixedDatabaseFact]
    public Task CrashAfterPostgresCommitReconcilesFromPostgresMarker() => CrashAndRecover("pg-delivered", true, 1);

    [MixedDatabaseFact]
    public Task SecondProcessCannotRollBackLiveOwner() => CrashAndRecover("hold-prepared", false, 0);

    [MixedDatabaseFact]
    public async Task AbortedPostgresWorkVetoesPreparedSqlServerBranch()
    {
        var sqlString = BranchTests.ConnectionString;
        var pgString = Environment.GetEnvironmentVariable("SQLCLIENT_XA_POSTGRES_CONNECTION")!;
        Assert.Equal("sqlclient_xa_test", new NpgsqlConnectionStringBuilder(pgString).Database);
        var dir = Directory.CreateTempSubdirectory("sqlxa-aborted-");
        var marker = Guid.NewGuid();
        using (var owner = new TransactionCoordinator(Path.Combine(dir.FullName, "journal.db"),
            [new SqlServerResource("sql", sqlString), new PostgresResource("pg", pgString)]))
        using (var tx = owner.Begin(TimeSpan.FromMinutes(1)))
        {
            using (var sql = tx.Rent("sql"))
                await sql.Connection.ExecuteAsync("INSERT dbo.SqlClientXaProbe (Id) VALUES (@marker)", new { marker });
            using (var pg = tx.Rent("pg"))
            {
                await pg.Connection.ExecuteAsync("INSERT INTO public.sqlclient_xa_probe(id) VALUES (@marker)", new { marker });
                var error = await Assert.ThrowsAsync<PostgresException>(() => pg.Connection.ExecuteScalarAsync<int>("SELECT 1 / 0"));
                Assert.Equal(PostgresErrorCodes.DivisionByZero, error.SqlState);
            }
            Assert.Throws<InvalidOperationException>(tx.Commit);
            var status = owner.GetStatus(tx.Id);
            Assert.True(status.Complete);
            Assert.Equal(Decision.Rollback, status.Decision);
        }
        using var observer = new SqlConnection(sqlString);
        Assert.Equal(0, await observer.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.SqlClientXaProbe WHERE Id=@marker", new { marker }));
        await using var pgObserver = new NpgsqlConnection(pgString);
        Assert.Equal(0, await pgObserver.ExecuteScalarAsync<int>("SELECT count(*) FROM public.sqlclient_xa_probe WHERE id=@marker", new { marker }));
        dir.Delete(recursive: true);
    }

    private static async Task CrashAndRecover(string checkpoint, bool expectCommit, int expectedAcknowledged)
    {
        var sqlString = BranchTests.ConnectionString;
        var pgString = Environment.GetEnvironmentVariable("SQLCLIENT_XA_POSTGRES_CONNECTION")!;
        if (new NpgsqlConnectionStringBuilder(pgString).Database != "sqlclient_xa_test")
            throw new InvalidOperationException("Configure the dedicated PostgreSQL database.");
        var directory = Directory.CreateTempSubdirectory("sqlxa-crash-");
        var path = Path.Combine(directory.FullName, "transactions.db");
        var marker = Guid.NewGuid();
        var start = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardInput = checkpoint == "hold-sql-registration"
        };
        foreach (var arg in new[] { Path.Combine(AppContext.BaseDirectory, "XASharp.Samples.CrashRecovery.dll"), "write", path, marker.ToString(), checkpoint })
            start.ArgumentList.Add(arg);
        using var child = Process.Start(start) ?? throw new InvalidOperationException("Could not run crash writer.");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        string output;
        try
        {
            if (checkpoint == "hold-sql-registration")
                output = await KillDuringSqlRegistration(child, sqlString, deadline.Token);
            else if (checkpoint == "hold-prepared")
            {
                string? line;
                var lines = new List<string>();
                do
                {
                    line = await child.StandardOutput.ReadLineAsync(deadline.Token);
                    Assert.NotNull(line);
                    lines.Add(line);
                } while (line != "Holding prepared branches");
                Assert.Throws<IOException>(() => new TransactionCoordinator(path, []));
                child.Kill(entireProcessTree: true);
                output = string.Join('\n', lines);
            }
            else
            {
                output = await child.StandardOutput.ReadToEndAsync(deadline.Token);
                Assert.Contains($"Crash checkpoint {checkpoint}", output);
            }
            await child.WaitForExitAsync(deadline.Token);
            Assert.NotEqual(0, child.ExitCode);
        }
        finally { if (!child.HasExited) { child.Kill(entireProcessTree: true); await child.WaitForExitAsync(); } }
        var id = Guid.Parse(output.Split('\n').Single(line => line.StartsWith("Transaction "))[12..].Trim());

        using (var restarted = new TransactionCoordinator(path, [
            new SqlServerResource("sql", sqlString), new PostgresResource("pg", pgString)]))
        {
            var before = restarted.GetStatus(id);
            Assert.Equal(expectCommit ? Decision.Commit : (Decision?)null, before.Decision);
            bool registering = checkpoint is "before-sql-start" or "hold-sql-registration";
            Assert.Equal(registering ? 1 : 2, before.Participants.Count);
            Assert.Equal(expectedAcknowledged, before.Participants.Count(p => p.Acknowledged));
            var result = Assert.Single(restarted.RecoverPending());
            // Unprepared work can remain associated briefly while the server notices client death.
            while (!result.Status.Complete && (registering || checkpoint is "before-prepare" or "sql-prepared"))
            {
                await Task.Delay(500, deadline.Token);
                result = Assert.Single(restarted.RecoverPending());
            }
            Assert.Empty(result.Errors);
            Assert.True(result.Status.Complete);
            Assert.Equal(expectCommit ? Decision.Commit : Decision.Rollback, result.Status.Decision);
            Assert.Empty(restarted.RecoverPending());
            if (registering)
            {
                var branch = Assert.Single(result.Status.Participants).Branch;
                var xid = new XaXid(0x53515841, branch.GlobalId.ToByteArray(), branch.Qualifier.ToByteArray());
                using var observer = new SqlConnection(sqlString);
                Assert.Equal(1, await observer.ExecuteScalarAsync<int>(
                    "SELECT COUNT(*) FROM dbo.XaBranchRegistration WHERE Xid=@key AND SqlTransactionId IS NULL", new { key = xid.ToString() }));
                using var rm = XaResource.Open(sqlString);
                Assert.DoesNotContain(xid, rm.Recover());
                await AssertRollbackVisible(sqlString, xid, deadline.Token);
                if (checkpoint == "before-sql-start")
                {
                    var duplicate = Assert.Throws<SqlException>(() => rm.StartTracked(xid, out _));
                    Assert.Equal(2627, duplicate.Number); // The same registration primary key fences every tracked Start.
                    rm.RollbackTracked(xid);
                    await AssertRollbackVisible(sqlString, xid, deadline.Token);
                }
            }
        }
        using var sql = new SqlConnection(sqlString);
        await using var pg = new NpgsqlConnection(pgString);
        Assert.Equal(expectCommit ? 1 : 0, await sql.ExecuteAsync("DELETE dbo.SqlClientXaProbe WHERE Id=@marker", new { marker }));
        Assert.Equal(expectCommit ? 1 : 0, await pg.ExecuteAsync("DELETE FROM public.sqlclient_xa_probe WHERE id=@marker", new { marker }));
        directory.Delete(recursive: true);
    }

    private static async Task AssertRollbackVisible(string connectionString, XaXid xid, CancellationToken stop)
    {
        // A zero-wait locking read can return Unknown while another branch holds a key-range lock.
        var elapsed = Stopwatch.StartNew();
        XaBranchOutcome observed = XaBranchOutcomes.Read(connectionString, xid);
        while (observed == XaBranchOutcome.Unknown && elapsed.Elapsed < TimeSpan.FromSeconds(5))
        {
            await Task.Delay(100, stop);
            observed = XaBranchOutcomes.Read(connectionString, xid);
        }
        Assert.Equal(XaBranchOutcome.RolledBack, observed);
    }

    private static async Task<string> KillDuringSqlRegistration(Process child, string connectionString, CancellationToken stop)
    {
        var transactionLine = await child.StandardOutput.ReadLineAsync(stop);
        var barrier = await child.StandardOutput.ReadLineAsync(stop);
        Assert.NotNull(transactionLine);
        Assert.NotNull(barrier);
        Assert.StartsWith("Awaiting registration lock ", barrier);
        var parts = barrier.Split(' ');
        var xid = new XaXid(0x53515841, Guid.Parse(parts[^2]).ToByteArray(), Guid.Parse(parts[^1]).ToByteArray());
        var key = new { key = xid.ToString() };
        using var blocker = new SqlConnection(connectionString);
        await blocker.OpenAsync(stop);
        using var gate = blocker.BeginTransaction();
        Assert.Equal(0, await blocker.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM dbo.XaBranchRegistration WITH (UPDLOCK, HOLDLOCK) WHERE Xid=@key", key, gate));
        await child.StandardInput.WriteLineAsync("locked");
        await child.StandardInput.FlushAsync(stop);

        // Observe only the test checkpoint. A dirty read can never establish a branch outcome.
        using var observer = new SqlConnection(connectionString);
        while (await observer.ExecuteScalarAsync<int>(new CommandDefinition(
            "SELECT COUNT(*) FROM dbo.XaBranchCommit WITH (READUNCOMMITTED) WHERE Xid=@key", key, cancellationToken: stop)) == 0)
            await Task.Delay(25, stop);
        child.Kill(entireProcessTree: true);
        await child.WaitForExitAsync(stop);
        return transactionLine;
    }
}
