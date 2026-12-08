using System.Transactions;
using Dapper;
using Microsoft.Data.SqlClient;
using Npgsql;
using XASharp;
using XASharp.PostgreSql;
using XASharp.SqlServer;
using XASharp.SqlServer.Xa;
using Xunit;

namespace XASharp.IntegrationTests;

public sealed class TransactionScopeTests
{
    private const string Insert = "INSERT dbo.SqlClientXaProbe (Id) VALUES (@id)";
    private const string Count = "SELECT COUNT(*) FROM dbo.SqlClientXaProbe WHERE Id = @id";
    private const string Delete = "DELETE dbo.SqlClientXaProbe WHERE Id = @id";

    public enum Enlistment { Automatic, Explicit, None }

    // Mirrors dotnet/SqlClient's TransactionEnlistmentTest matrix for the provider version used by XA.
    public static TheoryData<Enlistment, bool, bool, int> SqlClientOutcomes
    {
        get
        {
            var cases = new TheoryData<Enlistment, bool, bool, int>();
            foreach (var pooling in new[] { false, true })
            {
                cases.Add(Enlistment.Automatic, pooling, true, 1);
                cases.Add(Enlistment.Automatic, pooling, false, 0);
                cases.Add(Enlistment.Explicit, pooling, true, 1);
                cases.Add(Enlistment.Explicit, pooling, false, 0);
                cases.Add(Enlistment.None, pooling, false, 1);
            }
            return cases;
        }
    }

    [Trait("Subject", "SqlClient")]
    [XaTheory]
    [MemberData(nameof(SqlClientOutcomes))]
    public async Task SqlClientEnlistmentControlsThePersistedRow(
        Enlistment enlistment, bool pooling, bool completeScope, int expectedRows)
    {
        var settings = new SqlConnectionStringBuilder(BranchTests.ConnectionString)
        {
            Enlist = enlistment == Enlistment.Automatic, Pooling = pooling
        };
        var id = Guid.NewGuid();
        using var observer = new SqlConnection(BranchTests.ConnectionString);
        try
        {
            using (var writer = new SqlConnection(settings.ConnectionString))
            {
                if (enlistment != Enlistment.Automatic)
                    await writer.OpenAsync();
                using var scope = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled);
                if (enlistment == Enlistment.Automatic)
                    await writer.OpenAsync();
                if (enlistment == Enlistment.Explicit)
                    writer.EnlistTransaction(Transaction.Current);

                Assert.Equal(1, await writer.ExecuteAsync(Insert, new { id }));
                writer.Close();
                if (completeScope) scope.Complete();
            }
            Assert.Equal(expectedRows, await observer.ExecuteScalarAsync<int>(Count, new { id }));
        }
        finally
        {
            await observer.ExecuteAsync(Delete, new { id });
        }
    }

    [Trait("Subject", "SqlClient")]
    [XaTheory]
    [InlineData(IsolationLevel.ReadUncommitted, 1)]
    [InlineData(IsolationLevel.ReadCommitted, 2)]
    [InlineData(IsolationLevel.RepeatableRead, 3)]
    [InlineData(IsolationLevel.Serializable, 4)]
    public async Task ReopeningPooledConnectionRetainsScopeIsolation(IsolationLevel isolation, int sqlLevel)
    {
        var settings = new SqlConnectionStringBuilder(BranchTests.ConnectionString)
        {
            Pooling = true, MaxPoolSize = 1, Enlist = true, ApplicationName = $"scope-isolation-{isolation}"
        };
        using var scope = new TransactionScope(TransactionScopeOption.RequiresNew,
            new TransactionOptions { IsolationLevel = isolation }, TransactionScopeAsyncFlowOption.Enabled);
        using var connection = new SqlConnection(settings.ConnectionString);
        await connection.OpenAsync();
        var physical = connection.ClientConnectionId;
        const string sessionLevel = "SELECT transaction_isolation_level FROM sys.dm_exec_sessions WHERE session_id = @@SPID";
        Assert.Equal(sqlLevel, await connection.ExecuteScalarAsync<int>(sessionLevel));
        connection.Close();
        await connection.OpenAsync();
        Assert.Equal(physical, connection.ClientConnectionId);
        Assert.Equal(sqlLevel, await connection.ExecuteScalarAsync<int>(sessionLevel));
        scope.Complete();
    }

    [Trait("Subject", "SqlClient")]
    [XaTheory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task AbortingScopeWithAnOpenReaderPreservesTheNextQuery(bool pooling, bool mars)
    {
        var settings = new SqlConnectionStringBuilder(BranchTests.ConnectionString)
        {
            Enlist = true, Pooling = pooling, MultipleActiveResultSets = mars, MaxPoolSize = 1,
            ApplicationName = "scope-reader"
        };
        using (var connection = new SqlConnection(settings.ConnectionString))
        {
            using var command = new SqlCommand("SELECT 1 UNION ALL SELECT 1", connection);
            SqlDataReader reader;
            // End the scope while the first result is still unread (SqlClient regression #980).
            using (var scope = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
            {
                await connection.OpenAsync();
                reader = await command.ExecuteReaderAsync();
                Assert.True(reader.HasRows);
            }
            await reader.DisposeAsync();
        }
        using var next = new SqlConnection(settings.ConnectionString);
        Assert.Equal(2, await next.QuerySingleAsync<int>("SELECT 2"));
    }

    [Trait("Subject", "SqlClient")]
    [XaFact]
    public async Task PrepareVetoRollsBackAnEnlistedSqlWrite()
    {
        var id = Guid.NewGuid();
        var settings = new SqlConnectionStringBuilder(BranchTests.ConnectionString) { Enlist = true };
        using var observer = new SqlConnection(BranchTests.ConnectionString);
        try
        {
            using var connection = new SqlConnection(settings.ConnectionString);
            var veto = new PrepareVeto();
            await Assert.ThrowsAsync<TransactionAbortedException>(async () =>
            {
                using var scope = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled);
                await connection.OpenAsync();
                Assert.Equal(1, await connection.ExecuteAsync(Insert, new { id }));
                Transaction.Current!.EnlistVolatile(veto, EnlistmentOptions.None);
                scope.Complete();
            });
            Assert.True(veto.ReceivedPrepare);
            Assert.Equal(0, await observer.ExecuteScalarAsync<int>(Count, new { id }));
        }
        finally
        {
            await observer.ExecuteAsync(Delete, new { id });
        }
    }

    private sealed class PrepareVeto : IEnlistmentNotification
    {
        public bool ReceivedPrepare { get; private set; }
        public void Prepare(PreparingEnlistment enlistment)
        {
            ReceivedPrepare = true;
            enlistment.ForceRollback();
        }
        public void Commit(System.Transactions.Enlistment enlistment) => enlistment.Done();
        public void Rollback(System.Transactions.Enlistment enlistment) => enlistment.Done();
        public void InDoubt(System.Transactions.Enlistment enlistment) => enlistment.Done();
    }

    [Trait("Subject", "XaResource")]
    [XaTheory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task XaBranchAndAmbientSqlWriteFollowTheirOwnDecisions(bool commitXa, bool completeScope)
    {
        var settings = new SqlConnectionStringBuilder(BranchTests.ConnectionString) { Enlist = true };
        var ambientId = Guid.NewGuid();
        var xaId = Guid.NewGuid();
        using var observer = new SqlConnection(BranchTests.ConnectionString);
        try
        {
            using (var scope = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
            {
                var xid = XaXid.Create();
                using (var resource = XaResource.Open(settings.ConnectionString))
                {
                    var data = resource.Start(xid);
                    try
                    {
                        Assert.Equal(1, await data.ExecuteAsync(Insert, new { id = xaId }));
                    }
                    catch
                    {
                        if (resource.End(success: false) != XaVote.ReadOnly) resource.Rollback(xid);
                        throw;
                    }
                    Assert.Equal(XaVote.Ok, resource.End());
                    if (commitXa) resource.Commit(xid, onePhase: true);
                    else resource.Rollback(xid);
                }
                using var ordinary = new SqlConnection(settings.ConnectionString);
                await ordinary.OpenAsync();
                Assert.Equal(1, await ordinary.ExecuteAsync(Insert, new { id = ambientId }));
                if (completeScope) scope.Complete();
            }
            Assert.Equal(commitXa ? 1 : 0, await observer.ExecuteScalarAsync<int>(Count, new { id = xaId }));
            Assert.Equal(completeScope ? 1 : 0, await observer.ExecuteScalarAsync<int>(Count, new { id = ambientId }));
        }
        finally
        {
            await observer.ExecuteAsync(Delete, new[] { new { id = xaId }, new { id = ambientId } });
        }
    }

    [Trait("Subject", "TransactionCoordinator")]
    [MixedDatabaseFact]
    public Task SuppressedCoordinatorCommitsBothDatabasesWhenOuterScopeRollsBack() =>
        VerifySuppressedCoordinator(commitInner: true, completeOuter: false);

    [Trait("Subject", "TransactionCoordinator")]
    [MixedDatabaseFact]
    public Task SuppressedCoordinatorRollsBackBothDatabasesWhenOuterScopeCommits() =>
        VerifySuppressedCoordinator(commitInner: false, completeOuter: true);

    private static async Task VerifySuppressedCoordinator(bool commitInner, bool completeOuter)
    {
        var sql = new SqlConnectionStringBuilder(BranchTests.ConnectionString) { Enlist = true };
        var pg = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SQLCLIENT_XA_POSTGRES_CONNECTION"));
        Assert.Equal("sqlclient_xa_test", pg.Database);
        var innerId = Guid.NewGuid();
        var outerId = Guid.NewGuid();
        var directory = Directory.CreateTempSubdirectory("sqlxa-scope-");
        using var sqlObserver = new SqlConnection(BranchTests.ConnectionString);
        await using var pgObserver = new NpgsqlConnection(pg.ConnectionString);
        try
        {
            using var owner = new TransactionCoordinator(Path.Combine(directory.FullName, "journal.db"),
                [new SqlServerResource("sql", sql.ConnectionString), new PostgresResource("pg", pg.ConnectionString)]);
            using (var outer = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
            {
                var ambient = Transaction.Current;
                using (var suppressed = new TransactionScope(TransactionScopeOption.Suppress, TransactionScopeAsyncFlowOption.Enabled))
                {
                    using var tx = owner.Begin(TimeSpan.FromMinutes(1));
                    using (tx.Enter())
                    {
                        using (var lease = owner.Rent("sql"))
                            Assert.Equal(1, await lease.Connection.ExecuteAsync(Insert, new { id = innerId }));
                        using (var lease = owner.Rent("pg"))
                            Assert.Equal(1, await lease.Connection.ExecuteAsync(
                                "INSERT INTO public.sqlclient_xa_probe (id) VALUES (@id)", new { id = innerId }));
                    }
                    if (commitInner) tx.Commit();
                    else tx.Rollback();
                    var status = owner.GetStatus(tx.Id);
                    Assert.True(status.Complete);
                    Assert.Equal(commitInner ? Decision.Commit : Decision.Rollback, status.Decision);
                    suppressed.Complete();
                }
                Assert.Same(ambient, Transaction.Current);
                using var writer = new SqlConnection(sql.ConnectionString);
                await writer.OpenAsync();
                Assert.Equal(1, await writer.ExecuteAsync(Insert, new { id = outerId }));
                if (completeOuter) outer.Complete();
            }
            Assert.Equal(completeOuter ? 1 : 0, await sqlObserver.ExecuteScalarAsync<int>(Count, new { id = outerId }));
            Assert.Equal(commitInner ? 1 : 0, await sqlObserver.ExecuteScalarAsync<int>(Count, new { id = innerId }));
            Assert.Equal(commitInner ? 1 : 0, await pgObserver.ExecuteScalarAsync<int>(
                "SELECT count(*) FROM public.sqlclient_xa_probe WHERE id = @id", new { id = innerId }));
        }
        finally
        {
            await sqlObserver.ExecuteAsync(Delete, new[] { new { id = outerId }, new { id = innerId } });
            await pgObserver.ExecuteAsync("DELETE FROM public.sqlclient_xa_probe WHERE id = @id", new { id = innerId });
            directory.Delete(recursive: true);
        }
    }
}
