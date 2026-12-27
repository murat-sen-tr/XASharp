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

public sealed class CustomTableTheoryAttribute : TheoryAttribute
{
    public CustomTableTheoryAttribute() => Skip = new MixedDatabaseFactAttribute().Skip ??
        (Environment.GetEnvironmentVariable("SQLCLIENT_XA_CUSTOM_TABLE_TESTS") == "1" ? null
            : "Set SQLCLIENT_XA_CUSTOM_TABLE_TESTS=1 after installing the outcome tables under their custom names.");
}

/// <summary>Installed by the shipped scripts under names that need quoting on PostgreSQL.</summary>
[Trait("Subject", "TransactionCoordinator")]
public sealed class CustomTableTests : IDisposable
{
    private static readonly XaOutcomeTables SqlTables = new("XaCustom.Registration", "XaCustom.BranchMarker");
    private const string PgTable = "XaCustom.Branch_Outcome";
    private readonly string directory = Directory.CreateTempSubdirectory("sqlxa-names-").FullName;
    private readonly Guid marker = Guid.NewGuid();
    private string Journal => Path.Combine(directory, "journal.db");
    private static string Sql => BranchTests.ConnectionString;
    private static string Pg => Environment.GetEnvironmentVariable("SQLCLIENT_XA_POSTGRES_CONNECTION")!;
    public void Dispose() => Directory.Delete(directory, recursive: true);

    [CustomTableTheory]
    [InlineData("sql", true), InlineData("pg", true), InlineData("sql", false), InlineData("pg", false)]
    public void OutcomesAreKeptOnlyInTheConfiguredTables(string last, bool commit)
    {
        using var owner = new TransactionCoordinator(Journal, Custom());
        using var tx = Work(owner, last);
        if (commit) tx.Commit();
        else tx.Rollback();
        var status = owner.GetStatus(tx.Id);
        Assert.True(status.Complete);
        Assert.Equal(commit ? Decision.Commit : Decision.Rollback, status.Decision);

        var sql = status.Participants.Single(p => p.Resource == "sql").Branch;
        var xid = new XaXid(0x53515841, sql.GlobalId.ToByteArray(), sql.Qualifier.ToByteArray());
        Assert.Equal(commit ? XaBranchOutcome.Committed : XaBranchOutcome.RolledBack, XaBranchOutcomes.Read(Sql, xid, SqlTables));
        Assert.Equal(XaBranchOutcome.Unknown, XaBranchOutcomes.Read(Sql, xid));
        using var observer = new NpgsqlConnection(Pg);
        var pg = status.Participants.Single(p => p.Resource == "pg").Branch.Qualifier;
        Assert.Equal(commit, observer.ExecuteScalar<bool?>("SELECT committed FROM \"XaCustom\".\"Branch_Outcome\" WHERE branch_id=@pg", new { pg }));
        Assert.Equal(0, observer.ExecuteScalar<int>("SELECT count(*) FROM public.xa_branch_outcome WHERE branch_id=@pg", new { pg }));
        AssertRows(commit ? 1 : 0);
    }

    [CustomTableTheory, InlineData("sql"), InlineData("pg")]
    public void RenamingWithPendingWorkIsAnErrorAndNeverADecision(string last)
    {
        Guid id;
        var resources = Custom();
        int index = last == "sql" ? 0 : 1;
        resources[index] = new StopsAfterCommit((ILastResource)resources[index]);
        using (var owner = new TransactionCoordinator(Journal, resources))
        using (var tx = Work(owner, last))
        {
            id = tx.Id;
            Assert.Throws<RecoveryRequiredException>(tx.Commit);
            Assert.Null(owner.GetStatus(id).Decision);
        }
        using (var renamed = new TransactionCoordinator(Journal, [new SqlServerResource("sql", Sql), new PostgresResource("pg", Pg)]))
        {
            Assert.Contains("no longer matches", Assert.Single(Assert.Single(renamed.RecoverPending()).Errors));
            Assert.Null(renamed.GetStatus(id).Decision);
        }
        using var original = new TransactionCoordinator(Journal, Custom());
        Settle(original, id);
        Assert.Equal(Decision.Commit, original.GetStatus(id).Decision);
        AssertRows(1);
    }

    // A reservation lost in a server crash would let the fenced attach through. The fixture's extra column records the writer's setting.
    [CustomTableTheory, InlineData("off", "on"), InlineData("local", "local")]
    public void RollbackReservationIsDurableUnderAsynchronousDefaults(string configured, string expected)
    {
        var settings = new NpgsqlConnectionStringBuilder(Pg) { Options = $"-c synchronous_commit={configured}" };
        var id = new BranchId(Guid.NewGuid(), Guid.NewGuid());
        Assert.Equal(Decision.Rollback, new PostgresResource("pg", settings.ConnectionString, PgTable).Confirm(id));
        using var observer = new NpgsqlConnection(Pg);
        Assert.Equal(expected, observer.ExecuteScalar<string>(
            "SELECT writer_synchronous_commit FROM \"XaCustom\".\"Branch_Outcome\" WHERE branch_id=@pg", new { pg = id.Qualifier }));
    }

    private static IRecoverableResource[] Custom() => [new SqlServerResource("sql", Sql, SqlTables), new PostgresResource("pg", Pg, PgTable)];

    private ManagedTransaction Work(TransactionCoordinator owner, string last)
    {
        var tx = owner.Begin(Guid.NewGuid(), TimeSpan.FromMinutes(1), IsolationLevel.ReadCommitted);
        DbConnection connection = last == "sql" ? new SqlConnection(Sql) : new NpgsqlConnection(Pg);
        connection.Open();
        var local = connection.BeginTransaction();
        Insert(connection, local, last);
        tx.EnlistLast(last, connection, local);
        string other = last == "sql" ? "pg" : "sql";
        using var lease = tx.Rent(other);
        Insert(lease.Connection, null, other);
        return tx;
    }

    private void Insert(DbConnection connection, DbTransaction? local, string engine) => connection.Execute(engine == "sql"
        ? "INSERT dbo.SqlClientXaProbe (Id) VALUES (@marker)" : "INSERT INTO public.sqlclient_xa_probe(id) VALUES (@marker)", new { marker }, local);

    private void AssertRows(int expected)
    {
        using var sql = new SqlConnection(Sql);
        using var pg = new NpgsqlConnection(Pg);
        Assert.Equal((expected, expected), (sql.Execute("DELETE dbo.SqlClientXaProbe WHERE Id=@marker", new { marker }),
            pg.Execute("DELETE FROM public.sqlclient_xa_probe WHERE id=@marker", new { marker })));
    }

    private static void Settle(TransactionCoordinator owner, Guid id)
    {
        var elapsed = Stopwatch.StartNew();
        while (!owner.GetStatus(id).Complete)
        {
            var result = Assert.Single(owner.RecoverPending());
            if (result.Status.Complete) return;
            Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(60), string.Join(Environment.NewLine, result.Errors));
            Thread.Sleep(250);
        }
    }

    // The commit reaches the server, but this owner never learns it.
    private sealed class StopsAfterCommit(ILastResource inner) : IIsolatedTransactionResource, ILastResource
    {
        public string Key => inner.Key;
        public string RecoveryIdentity => inner.RecoveryIdentity;
        public ITransactionBranch Start(BranchId id, TimeSpan remaining) => throw new NotSupportedException();
        public ITransactionBranch Start(BranchId id, TimeSpan remaining, IsolationLevel isolation) => throw new NotSupportedException();
        public void Resolve(BranchId id, Decision decision) => inner.Resolve(id, decision);
        public void Attach(BranchId id, DbConnection connection, DbTransaction transaction) => inner.Attach(id, connection, transaction);
        public void Commit(BranchId id, DbConnection connection, DbTransaction transaction)
        {
            inner.Commit(id, connection, transaction);
            throw new IOException("Lost commit reply.");
        }
        public Decision Confirm(BranchId id) => throw new TimeoutException("Outcome is not readable.");
    }
}
