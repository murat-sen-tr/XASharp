using System.Data;
using Dapper;
using Microsoft.Data.SqlClient;
using Npgsql;
using XASharp;
using XASharp.PostgreSql;
using XASharp.SqlServer;
using Xunit;

namespace XASharp.IntegrationTests;

[Trait("Subject", "TransactionCoordinator")]
public sealed class CoordinatorScopeContractTests : IDisposable
{
    private const string Insert = "INSERT dbo.SqlClientXaProbe (Id) VALUES (@id)";
    // Phase two can be acknowledged before the row version is visible. A locking read waits for the branch to finish.
    private const string Count = "SELECT COUNT(*) FROM dbo.SqlClientXaProbe WITH (READCOMMITTEDLOCK) WHERE Id = @id";
    private const string SessionLevel = "SELECT transaction_isolation_level FROM sys.dm_exec_sessions WHERE session_id = @@SPID";
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(1);

    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("sqlxa-contract-");
    private readonly string sql = BranchTests.ConnectionString;
    private readonly Guid id = Guid.NewGuid();
    private readonly Guid other = Guid.NewGuid();
    private readonly Guid independent = Guid.NewGuid();
    private string? postgres;

    private TransactionCoordinator OpenOwner(params ITransactionResource[] additionalResources) =>
        new(Path.Combine(directory.FullName, "journal.db"), [new SqlServerResource("sql", sql), .. additionalResources]);

    private static void AssertDecision(TransactionCoordinator owner, Guid txId, Decision decision, params string[] resources)
    {
        var status = owner.GetStatus(txId);
        Assert.True(status.Complete);
        Assert.Equal(decision, status.Decision);
        Assert.Equal(resources.Order(), status.Participants.Select(p => p.Resource).Order());
        Assert.Equal(resources.Length, status.Participants.Select(p => p.Branch.Qualifier).Distinct().Count());
        Assert.All(status.Participants, p =>
        {
            Assert.Equal(txId, p.Branch.GlobalId);
            Assert.True(p.Acknowledged);
        });
    }

    [XaTheory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task AmbientAndExplicitLeasesControlSqlWrites(bool ambient, bool commit)
    {
        using var owner = OpenOwner();
        using var tx = owner.Begin(Timeout);
        using var observer = new SqlConnection(sql);
        using (ambient ? tx.Enter() : null)
        {
            if (!ambient) Assert.Throws<InvalidOperationException>(() => owner.Rent("sql"));
            using (var lease = ambient ? owner.Rent("sql") : tx.Rent("sql"))
            {
                Assert.Equal(1, await lease.Connection.ExecuteAsync(Insert, new { id }));
                // Exercise SqlBulkCopy on the very same XA branch as the command.
                using var rows = new DataTable();
                rows.Columns.Add("Id", typeof(Guid));
                rows.Rows.Add(other);
                using var bulk = new SqlBulkCopy((SqlConnection)lease.Connection) { DestinationTableName = "dbo.SqlClientXaProbe" };
                await bulk.WriteToServerAsync(rows);
            }
            // Ordinary Open has no implicit relationship with TransactionContext.Current.
            using var ordinary = new SqlConnection(new SqlConnectionStringBuilder(sql) { Enlist = true }.ConnectionString);
            Assert.Equal(1, await ordinary.ExecuteAsync(Insert, new { id = independent }));
        }

        if (commit) tx.Commit();
        else tx.Dispose();
        AssertDecision(owner, tx.Id, commit ? Decision.Commit : Decision.Rollback, "sql");
        Assert.Equal(commit ? 1 : 0, await observer.ExecuteScalarAsync<int>(Count, new { id }));
        Assert.Equal(commit ? 1 : 0, await observer.ExecuteScalarAsync<int>(Count, new { id = other }));
        Assert.Equal(1, await observer.ExecuteScalarAsync<int>(Count, new { id = independent }));
    }

    [XaFact]
    public async Task OpenReaderDefersRollbackUntilLeaseReturns()
    {
        using var owner = OpenOwner();
        using var tx = owner.Begin(Timeout);
        Guid firstConnection;
        using (var lease = tx.Rent("sql"))
        {
            firstConnection = ((SqlConnection)lease.Connection).ClientConnectionId;
            Assert.Equal(1, await lease.Connection.ExecuteAsync(Insert, new { id }));
            using var command = lease.Connection.CreateCommand();
            command.CommandText = "SELECT 7 UNION ALL SELECT 7";
            using var reader = await command.ExecuteReaderAsync();
            Assert.Throws<InvalidOperationException>(tx.Commit);
            tx.Dispose();
            Assert.Null(owner.GetStatus(tx.Id).Decision);
            Assert.True(await reader.ReadAsync());
            Assert.Equal(7, reader.GetInt32(0));
        }
        AssertDecision(owner, tx.Id, Decision.Rollback, "sql");
        using var observer = new SqlConnection(sql);
        Assert.Equal(0, await observer.ExecuteScalarAsync<int>(Count, new { id }));

        using var next = owner.Begin(Timeout);
        using (var lease = next.Rent("sql"))
        {
            Assert.NotEqual(firstConnection, ((SqlConnection)lease.Connection).ClientConnectionId);
            Assert.Equal(42, await lease.Connection.QuerySingleAsync<int>("SELECT 42"));
        }
        next.Commit();
    }

    [XaFact]
    public async Task OverlappingManagedTransactionsKeepTheirWritesSeparate()
    {
        using var owner = OpenOwner();
        using var first = owner.Begin(Timeout);
        using var second = owner.Begin(Timeout);
        async Task<Guid> Write(ManagedTransaction tx, Guid marker)
        {
            using (tx.Enter())
            {
                await Task.Yield();
                Assert.Same(tx, TransactionContext.Current);
                using var lease = owner.Rent("sql");
                Assert.Equal(1, await lease.Connection.ExecuteAsync(Insert, new { id = marker }));
                return ((SqlConnection)lease.Connection).ClientConnectionId;
            }
        }

        var sessions = await Task.WhenAll(Write(first, id), Write(second, other));
        Assert.Null(TransactionContext.Current);
        Assert.NotEqual(sessions[0], sessions[1]);
        second.Commit();
        first.Rollback();
        AssertDecision(owner, first.Id, Decision.Rollback, "sql");
        AssertDecision(owner, second.Id, Decision.Commit, "sql");
        using var observer = new SqlConnection(sql);
        Assert.Equal(0, await observer.ExecuteScalarAsync<int>(Count, new { id }));
        Assert.Equal(1, await observer.ExecuteScalarAsync<int>(Count, new { id = other }));
    }

    [XaFact]
    public async Task SqlSessionIsolationStaysWithItsManagedBranch()
    {
        using var owner = OpenOwner();
        using var first = owner.Begin(Timeout);
        Guid firstConnection;
        int originalLevel, changedLevel;
        using (var lease = first.Rent("sql"))
        {
            firstConnection = ((SqlConnection)lease.Connection).ClientConnectionId;
            originalLevel = await lease.Connection.ExecuteScalarAsync<int>(SessionLevel);
            changedLevel = originalLevel == 1 ? 2 : 1;
            await lease.Connection.ExecuteAsync(changedLevel == 1
                ? "SET TRANSACTION ISOLATION LEVEL READ UNCOMMITTED"
                : "SET TRANSACTION ISOLATION LEVEL READ COMMITTED");
        }
        using (var lease = first.Rent("sql"))
        {
            Assert.Equal(firstConnection, ((SqlConnection)lease.Connection).ClientConnectionId);
            Assert.Equal(changedLevel, await lease.Connection.ExecuteScalarAsync<int>(SessionLevel));
        }
        first.Commit();

        using var second = owner.Begin(Timeout);
        using (var lease = second.Rent("sql"))
        {
            Assert.NotEqual(firstConnection, ((SqlConnection)lease.Connection).ClientConnectionId);
            Assert.Equal(originalLevel, await lease.Connection.ExecuteScalarAsync<int>(SessionLevel));
        }
        second.Commit();
    }

    [MixedDatabaseFact]
    public async Task FailedPostgresStartRetainsRollbackForRecoveryWithAWritableSession()
    {
        var pg = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SQLCLIENT_XA_POSTGRES_CONNECTION"));
        Assert.Equal("sqlclient_xa_test", pg.Database);
        postgres = pg.ConnectionString;
        pg.Options = (pg.Options + " -c default_transaction_read_only=on").Trim();
        Guid txId;
        using (var owner = OpenOwner(new PostgresResource("pg", pg.ConnectionString)))
        using (var tx = owner.Begin(Timeout))
        {
            txId = tx.Id;
            using (var lease = tx.Rent("sql"))
                Assert.Equal(1, await lease.Connection.ExecuteAsync(Insert, new { id }));
            var error = Assert.Throws<PostgresException>(() => tx.Rent("pg"));
            Assert.Equal(PostgresErrorCodes.ReadOnlySqlTransaction, error.SqlState);
            Assert.Equal(txId, Assert.Throws<RecoveryRequiredException>(tx.Commit).TransactionId);
            var status = owner.GetStatus(txId);
            Assert.Equal(Decision.Rollback, status.Decision);
            Assert.False(status.Complete);
            Assert.True(status.Participants.Single(p => p.Resource == "sql").Acknowledged);
            Assert.False(status.Participants.Single(p => p.Resource == "pg").Acknowledged);
        }

        using var restarted = new TransactionCoordinator(Path.Combine(directory.FullName, "journal.db"),
            [new SqlServerResource("sql", sql), new PostgresResource("pg", postgres)], createJournalIfMissing: false);
        var result = Assert.Single(restarted.RecoverPending());
        Assert.Empty(result.Errors);
        AssertDecision(restarted, txId, Decision.Rollback, "sql", "pg");
        Assert.Empty(restarted.RecoverPending());
        var pgBranch = result.Status.Participants.Single(p => p.Resource == "pg").Branch;
        await using var pgObserver = new NpgsqlConnection(postgres);
        Assert.False(await pgObserver.QuerySingleAsync<bool>(
            "SELECT committed FROM public.xa_branch_outcome WHERE global_id = @GlobalId AND branch_id = @Qualifier", pgBranch));
        using var sqlObserver = new SqlConnection(sql);
        Assert.Equal(0, await sqlObserver.ExecuteScalarAsync<int>(Count, new { id }));
    }

    [MixedDatabaseFact]
    public async Task LosingTheSqlSessionVetoesCommitAcrossBothResources()
    {
        var pg = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SQLCLIENT_XA_POSTGRES_CONNECTION"));
        Assert.Equal("sqlclient_xa_test", pg.Database);
        postgres = pg.ConnectionString;
        using var owner = OpenOwner(new PostgresResource("pg", postgres));
        using var tx = owner.Begin(Timeout);
        using (var lease = tx.Rent("pg"))
            Assert.Equal(1, await lease.Connection.ExecuteAsync("INSERT INTO public.sqlclient_xa_probe (id) VALUES (@id)", new { id }));
        using (var lease = tx.Rent("sql"))
        {
            Assert.Equal(1, await lease.Connection.ExecuteAsync(Insert, new { id }));
            lease.Connection.Close();
        }

        Assert.Throws<InvalidOperationException>(tx.Commit);
        AssertDecision(owner, tx.Id, Decision.Rollback, "sql", "pg");
        using var sqlObserver = new SqlConnection(sql);
        await using var pgObserver = new NpgsqlConnection(postgres);
        Assert.Equal(0, await sqlObserver.ExecuteScalarAsync<int>(Count, new { id }));
        Assert.Equal(0, await pgObserver.ExecuteScalarAsync<int>("SELECT count(*) FROM public.sqlclient_xa_probe WHERE id = @id", new { id }));
    }

    public void Dispose()
    {
        try
        {
            using var observer = new SqlConnection(sql);
            observer.Execute("DELETE dbo.SqlClientXaProbe WHERE Id IN (@id, @other, @independent)", new { id, other, independent });
            if (postgres is not null)
            {
                using var pg = new NpgsqlConnection(postgres);
                pg.Execute("DELETE FROM public.sqlclient_xa_probe WHERE id = @id", new { id });
            }
        }
        finally { directory.Delete(recursive: true); }
    }
}
