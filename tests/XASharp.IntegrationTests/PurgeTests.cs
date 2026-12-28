using System.Data;
using System.Data.Common;
using System.Diagnostics;
using Dapper;
using Microsoft.Data.SqlClient;
using Npgsql;
using XASharp;
using XASharp.PostgreSql;
using XASharp.SqlServer;
using XASharp.SqlServer.Xa;
using Xunit;

namespace XASharp.IntegrationTests;

/// <summary>Forgetting finished transactions on both engines, with either engine as the last resource.</summary>
[Trait("Subject", "TransactionCoordinator")]
public sealed class PurgeTests : IDisposable
{
    private readonly string directory = Directory.CreateTempSubdirectory("sqlxa-purge-").FullName;
    private readonly Clock clock = new();
    private readonly List<Guid> probes = [];
    private string Journal => Path.Combine(directory, "journal.db");
    private static readonly TimeSpan Retention = TimeSpan.FromDays(7), Later = TimeSpan.FromDays(8);

    public void Dispose()
    {
        using (var sql = Connect("sql")) sql.Execute("DELETE dbo.SqlClientXaProbe WHERE Id IN @probes", new { probes });
        using (var pg = Connect("pg")) pg.Execute("DELETE FROM public.sqlclient_xa_probe WHERE id = ANY(@probes)", new { probes = probes.ToArray() });
        Directory.Delete(directory, recursive: true);
    }

    private static string Pg
    {
        get
        {
            var value = Environment.GetEnvironmentVariable("SQLCLIENT_XA_POSTGRES_CONNECTION")!;
            Assert.Equal("sqlclient_xa_test", new NpgsqlConnectionStringBuilder(value).Database);
            return value;
        }
    }

    // The undecided transaction committed its last resource before the owner died. Forgetting its marker would turn it into a rollback.
    [MixedDatabaseTheory, InlineData("sql"), InlineData("pg")]
    public async Task OnlyCompleteTransactionsPastRetentionLoseTheirMarkers(string last)
    {
        var (killed, killedProbe) = await KillOwnerAfterTheLastResourceCommits(last);
        using var owner = Coordinator();
        var (old, _) = Write(owner, last);
        Assert.Equal((2, 1), Markers(old));
        var killedMarkers = Markers(killed);
        Assert.Empty(owner.PurgeCompleted(Retention));

        clock.Advance(Later);
        var (fresh, _) = Write(owner, last);
        using var active = owner.Begin(Guid.NewGuid(), TimeSpan.FromMinutes(1), IsolationLevel.ReadCommitted);
        var activeProbe = Enlist(active, last);
        var purged = owner.PurgeCompleted(Retention);

        Assert.Equal(old, Assert.Single(purged).Status.Id);
        Assert.Empty(purged[0].Errors);
        Assert.Equal((0, 0), Markers(old));
        Assert.Equal((2, 1), Markers(fresh));
        Assert.Null(owner.GetStatus(killed).Decision);
        Assert.Equal(killedMarkers, Markers(killed));

        active.Commit();
        Assert.Equal((1, 1), Rows(activeProbe));
        Settle(owner, killed);
        Assert.Equal(Decision.Commit, owner.GetStatus(killed).Decision);
        Assert.Equal((1, 1), Rows(killedProbe));
    }

    // A rollback leaves fences behind: the PostgreSQL abort marker and the SQL Server registration without a commit marker.
    [MixedDatabaseTheory, InlineData("sql"), InlineData("pg")]
    public void RolledBackTransactionLosesItsFences(string last)
    {
        using var owner = Coordinator();
        Guid id, probe;
        using (var tx = owner.Begin(Guid.NewGuid(), TimeSpan.FromMinutes(1), IsolationLevel.ReadCommitted))
        {
            probe = Enlist(tx, last);
            tx.Rollback();
            id = tx.Id;
        }
        Assert.Equal(Decision.Rollback, owner.GetStatus(id).Decision);
        Assert.True(owner.GetStatus(id).Complete);
        Assert.Equal((0, 0), Rows(probe));
        var (sql, pg) = Markers(id);
        Assert.Equal(1, pg);
        Assert.InRange(sql, 1, 2);
        Assert.Empty(owner.PurgeCompleted(Retention));

        clock.Advance(Later);
        Assert.Empty(Assert.Single(owner.PurgeCompleted(Retention)).Errors);
        Assert.Equal((0, 0), Markers(id));
    }

    [CustomTableTheory, InlineData("sql"), InlineData("pg")]
    public void CustomTablesAreTheOnesPurged(string last)
    {
        using var owner = Coordinator(custom: true);
        var (id, _) = Write(owner, last);
        Assert.Equal((2, 1), Markers(id, custom: true));
        Assert.Equal((0, 0), Markers(id));
        Assert.Empty(owner.PurgeCompleted(Retention));

        clock.Advance(Later);
        Assert.Empty(Assert.Single(owner.PurgeCompleted(Retention)).Errors);
        Assert.Equal((0, 0), Markers(id, custom: true));
    }

    [MixedDatabaseTheory, InlineData("sql"), InlineData("pg")]
    public void UnreachableTargetKeepsTheJournalRecordUntilItReturns(string down)
    {
        Guid both, elsewhere;
        using (var owner = Coordinator())
        {
            both = Write(owner, down).Id;
            elsewhere = Write(owner, Other(down), branch: false).Id;
            Assert.Empty(owner.PurgeCompleted(Retention));
        }
        clock.Advance(Later);
        using (var owner = Coordinator(unreachable: down))
        {
            var results = owner.PurgeCompleted(Retention);
            Assert.Contains(results, r => r.Status.Id == elsewhere && r.Errors.Count == 0);
            var failed = Assert.Single(results, r => r.Errors.Count > 0);
            Assert.Equal(both, failed.Status.Id);
            Assert.StartsWith(down + ": ", Assert.Single(failed.Errors));
            Assert.True(owner.GetStatus(both).Complete);
            Assert.Equal((0, 0), Markers(elsewhere));
            Assert.NotEqual(0, down == "sql" ? Markers(both).Sql : Markers(both).Pg);
        }
        using (var owner = Coordinator())
        {
            Assert.Empty(Assert.Single(owner.PurgeCompleted(Retention)).Errors);
            Assert.Throws<KeyNotFoundException>(() => owner.GetStatus(both));
            Assert.Equal((0, 0), Markers(both));
        }
    }

    [MixedDatabaseTheory, InlineData("sql"), InlineData("pg")]
    public void TransactionForgottenAtItsTargetsIsRemovedFromTheJournalNextRound(string last)
    {
        using var owner = Coordinator();
        var (id, _) = Write(owner, last);
        // The previous round deleted the evidence at both targets and died before it deleted the journal record.
        foreach (var participant in owner.GetStatus(id).Participants)
            ((IForgettableResource)Resource(participant.Resource)).Forget(participant.Branch);
        Assert.Equal((0, 0), Markers(id));
        Assert.True(owner.GetStatus(id).Complete);
        Assert.Empty(owner.PurgeCompleted(Retention));

        clock.Advance(Later);
        Assert.Empty(Assert.Single(owner.PurgeCompleted(Retention)).Errors);
        Assert.Throws<KeyNotFoundException>(() => owner.GetStatus(id));
    }

    [MixedDatabaseTheory, InlineData("sql"), InlineData("pg")]
    public async Task CommitAndRecoveryRunWhilePurging(string last)
    {
        var (killed, killedProbe) = await KillOwnerAfterTheLastResourceCommits(last);
        using var owner = Coordinator();
        var retention = TimeSpan.FromMinutes(1);
        var written = new List<(Guid Id, Guid Probe)>();
        var errors = new List<string>();
        int purged = 0;
        using var stop = new CancellationTokenSource();
        var purging = Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                var results = owner.PurgeCompleted(retention);
                purged += results.Count(r => r.Errors.Count == 0);
                errors.AddRange(results.SelectMany(r => r.Errors));
            }
        });
        for (int i = 0; i < 10; i++)
        {
            written.Add(Write(owner, i % 2 == 0 ? last : Other(last)));
            clock.Advance(TimeSpan.FromMinutes(2));
        }
        Settle(owner, killed);
        await stop.CancelAsync();
        await purging;

        Assert.Equal(Decision.Commit, owner.GetStatus(killed).Decision);
        for (int round = 0; round < 3; round++)
        {
            clock.Advance(TimeSpan.FromMinutes(2));
            owner.PurgeCompleted(retention);
        }
        foreach (var (id, probe) in written.Append((killed, killedProbe)))
        {
            Assert.Throws<KeyNotFoundException>(() => owner.GetStatus(id));
            Assert.Equal((0, 0), Markers(id));
            Assert.Equal((1, 1), Rows(probe));
        }
        Assert.True(purged > 0, "No transaction was purged while others committed.");
        Assert.Empty(owner.RecoverPending());
        Console.WriteLine($"Purged during writes: {purged}; transient errors: {errors.Count} {string.Join(" | ", errors.Distinct())}");
    }

    private async Task<(Guid Id, Guid Probe)> KillOwnerAfterTheLastResourceCommits(string last)
    {
        var probe = NewProbe();
        var (exitCode, output) = await LastResourceTests.RunSample("write-last", Journal, probe.ToString(), last, "committed");
        Assert.Contains("Crash checkpoint committed", output);
        Assert.NotEqual(0, exitCode);
        return (Guid.Parse(output.Split('\n').Single(line => line.StartsWith("Transaction "))[12..].Trim()), probe);
    }

    private static string Other(string engine) => engine == "sql" ? "pg" : "sql";

    private static IRecoverableResource Resource(string engine, string? user = null, bool custom = false) => engine == "sql"
        ? new SqlServerResource("sql", user is null ? BranchTests.ConnectionString
            : new SqlConnectionStringBuilder(BranchTests.ConnectionString) { UserID = user }.ConnectionString,
            custom ? new XaOutcomeTables("XaCustom.Registration", "XaCustom.BranchMarker") : null)
        : custom ? new PostgresResource("pg", Pg, "XaCustom.Branch_Outcome")
        : new PostgresResource("pg", user is null ? Pg : new NpgsqlConnectionStringBuilder(Pg) { Username = user }.ConnectionString);

    // An unknown login keeps the recovery identity, so the journal still binds to the resource. A wrong password is not
    // enough: a local PostgreSQL server often trusts loopback connections.
    private TransactionCoordinator Coordinator(string? unreachable = null, bool custom = false) => new(Journal, new[]
    {
        Resource("sql", unreachable == "sql" ? "xa_absent" : null, custom), Resource("pg", unreachable == "pg" ? "xa_absent" : null, custom)
    }, clock);

    private static DbConnection Connect(string engine)
    {
        DbConnection connection = engine == "sql" ? new SqlConnection(BranchTests.ConnectionString) : new NpgsqlConnection(Pg);
        connection.Open();
        return connection;
    }

    private Guid NewProbe()
    {
        var probe = Guid.NewGuid();
        lock (probes) probes.Add(probe);
        return probe;
    }

    private (Guid Id, Guid Probe) Write(TransactionCoordinator owner, string last, bool branch = true)
    {
        using var tx = owner.Begin(Guid.NewGuid(), TimeSpan.FromMinutes(1), IsolationLevel.ReadCommitted);
        var probe = branch ? Enlist(tx, last) : EnlistLast(tx, last, NewProbe());
        tx.Commit();
        return (tx.Id, probe);
    }

    private Guid Enlist(ManagedTransaction tx, string last)
    {
        var probe = EnlistLast(tx, last, NewProbe());
        using var lease = tx.Rent(Other(last));
        Insert(lease.Connection, null, Other(last), probe);
        return probe;
    }

    private static Guid EnlistLast(ManagedTransaction tx, string last, Guid probe)
    {
        var connection = Connect(last);
        var local = connection.BeginTransaction();
        Insert(connection, local, last, probe);
        tx.EnlistLast(last, connection, local);
        return probe;
    }

    private static void Insert(DbConnection connection, DbTransaction? local, string engine, Guid probe) => Assert.Equal(1, connection.Execute(
        engine == "sql" ? "INSERT dbo.SqlClientXaProbe (Id) VALUES (@probe)" : "INSERT INTO public.sqlclient_xa_probe(id) VALUES (@probe)",
        new { probe }, local));

    private static (int Sql, int Pg) Rows(Guid probe)
    {
        using DbConnection sql = Connect("sql"), pg = Connect("pg");
        return (sql.ExecuteScalar<int>("SELECT COUNT(*) FROM dbo.SqlClientXaProbe WHERE Id=@probe", new { probe }),
            pg.ExecuteScalar<int>("SELECT count(*)::int FROM public.sqlclient_xa_probe WHERE id=@probe", new { probe }));
    }

    // SQL Server: one registration and one commit marker per branch. PostgreSQL: one outcome row per branch.
    private static (int Sql, int Pg) Markers(Guid id, bool custom = false)
    {
        string xid = $"53515841/{Convert.ToHexString(id.ToByteArray())}/%";
        var (registration, commit, outcome) = custom
            ? ("XaCustom.Registration", "XaCustom.BranchMarker", "\"XaCustom\".\"Branch_Outcome\"")
            : ("dbo.XaBranchRegistration", "dbo.XaBranchCommit", "public.xa_branch_outcome");
        using DbConnection sql = Connect("sql"), pg = Connect("pg");
        return (sql.ExecuteScalar<int>($"""
                SELECT (SELECT COUNT(*) FROM {registration} WHERE Xid LIKE @xid)
                     + (SELECT COUNT(*) FROM {commit} WHERE Xid LIKE @xid)
                """, new { xid }),
            pg.ExecuteScalar<int>($"SELECT count(*)::int FROM {outcome} WHERE global_id=@id", new { id }));
    }

    // The server can take a moment to notice a dead client and release the marker or the prepared branch.
    private static void Settle(TransactionCoordinator owner, Guid id)
    {
        var elapsed = Stopwatch.StartNew();
        while (!owner.GetStatus(id).Complete)
        {
            var result = owner.RecoverPending().SingleOrDefault(r => r.Status.Id == id);
            if (result?.Status.Complete == true) return;
            Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(60), string.Join(Environment.NewLine, result?.Errors ?? []));
            Thread.Sleep(250);
        }
    }

    private sealed class Clock : TimeProvider
    {
        private long ticks = DateTimeOffset.UtcNow.UtcTicks;
        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref ticks), TimeSpan.Zero);
        public void Advance(TimeSpan by) => Interlocked.Add(ref ticks, by.Ticks);
    }
}
