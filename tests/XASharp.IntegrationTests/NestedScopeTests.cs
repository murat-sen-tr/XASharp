using System.Data.Common;
using System.Transactions;
using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using XASharp;
using XASharp.PostgreSql;
using XASharp.SqlServer;
using XASharp.SystemTransactions;
using XASharp.SqlServer.Xa;
using Xunit;

namespace XASharp.IntegrationTests;

public sealed class NestedScopeTheoryAttribute : TheoryAttribute
{
    public NestedScopeTheoryAttribute()
    {
        Skip = XaFactAttribute.ConfigurationSkip;
        if (Environment.GetEnvironmentVariable("SQLCLIENT_XA_NESTED_TESTS") != "1")
            Skip = "Enable SQLCLIENT_XA_NESTED_TESTS and provision the four dedicated databases and logins.";
    }
}

[Trait("Subject", "TransactionCoordinator")]
public sealed class NestedScopeTests
{
    public enum Outcome { Commit, IncompleteInnerScope, LastUpdateFails }

    [NestedScopeTheory]
    [InlineData(Outcome.Commit)]
    [InlineData(Outcome.IncompleteInnerScope)]
    [InlineData(Outcome.LastUpdateFails)]
    public async Task TenUpdatesAcrossNestedScopesShareOneDecision(Outcome outcome)
    {
        var orders = new Endpoint("orders", "SqlXaOrdersTest", "xa_orders", "dbo.orders", "requested, reserved, shipped", [0, 0, 0], [3, 3, 3], true);
        var stock = new Endpoint("stock", "sqlxa_stock_test", "xa_stock", "public.stock", "available, reserved, packed, shipped", [10, 0, 0, 0], [7, 0, 0, 3], false);
        var billing = new Endpoint("billing", "SqlXaBillingTest", "xa_billing", "dbo.billing", "gross, discount, paid", [0, 0, 0], [120, 12, 108], true);
        var ledger = new Endpoint("ledger", "sqlxa_ledger_test", "xa_ledger", "public.ledger", "receivable, cash, postings", [0, 0, 0], [0, 108, 2], false);
        Endpoint[] endpoints = [orders, stock, billing, ledger];
        var id = Guid.NewGuid();
        var directory = Directory.CreateTempSubdirectory("sqlxa-nested-");
        var journal = Path.Combine(directory.FullName, "transactions.db");
        var seeded = new List<Endpoint>();
        var sessions = new Dictionary<string, (int Session, string Transaction)>();
        int updated = 0;
        bool started = false, resolved = false;
        try
        {
            var prepared = new List<string>();
            using var owner = new TransactionCoordinator(journal, endpoints.Select(e => new ObservedResource(e, prepared)));
            var adapter = new TransactionScopeAdapter(owner, TimeSpan.FromMinutes(1));
            var sources = endpoints.ToDictionary(endpoint => endpoint.Key, endpoint => adapter.CreateDataSource(endpoint.Key));
            foreach (var endpoint in endpoints)
            {
                await using var db = endpoint.Observer();
                var peer = endpoints.Single(e => e.IsSql == endpoint.IsSql && e != endpoint).Database;
                // Independent readers below must be able to see the last committed version while writers hold locks.
                if (endpoint.IsSql)
                {
                    Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT is_read_committed_snapshot_on FROM sys.databases WHERE database_id = DB_ID()"));
                    Assert.Equal(0, await db.QuerySingleAsync<int>("SELECT HAS_DBACCESS(@peer)", new { peer }));
                }
                else
                    Assert.False(await db.QuerySingleAsync<bool>("SELECT has_database_privilege(session_user, @peer, 'CONNECT')", new { peer }));
                Assert.Equal(1, await db.ExecuteAsync($"INSERT INTO {endpoint.Table} (run_id) VALUES (@id)", new { id }));
                seeded.Add(endpoint);
                await AssertRow(db, endpoint, id, endpoint.Before);
            }

            Guid transactionId = default;
            string? ambientId = null;
            var parameters = new { id, units = 3, unitPrice = 40, discount = 12, charge = 108, settlement = outcome == Outcome.LastUpdateFails ? 109 : 108 };
            async Task Update(Endpoint endpoint, string sql)
            {
                await Task.Yield();
                Assert.Equal(ambientId, Transaction.Current!.TransactionInformation.LocalIdentifier);
                await using DbConnection connection = sources[endpoint.Key].CreateConnection();
                Assert.Equal(System.Data.ConnectionState.Closed, connection.State);
                await connection.OpenAsync();
                transactionId = transactionId == default ? adapter.CurrentTransactionId!.Value : transactionId;
                Assert.Equal(transactionId, adapter.CurrentTransactionId);
                var level = await connection.ExecuteScalarAsync<string>(endpoint.IsSql
                    ? "SELECT CONVERT(varchar(2),transaction_isolation_level) FROM sys.dm_exec_sessions WHERE session_id=@@SPID"
                    : "SHOW transaction_isolation");
                Assert.Equal(endpoint.IsSql ? "4" : "serializable", level);
                var identity = await connection.QuerySingleAsync<(string Db, string Login, string DbUser, int Session, string Transaction)>(
                    endpoint.IsSql
                        ? "SELECT DB_NAME(), ORIGINAL_LOGIN(), USER_NAME(), CONVERT(int,@@SPID), CONVERT(varchar(32),CURRENT_TRANSACTION_ID())"
                        : "SELECT current_database(), session_user, current_user, pg_backend_pid(), pg_current_xact_id()::text");
                Assert.Equal(endpoint.Database, identity.Db);
                Assert.Equal(endpoint.Login, identity.Login);
                Assert.Equal(endpoint.Login, identity.DbUser);
                var physical = (identity.Session, identity.Transaction);
                if (!sessions.TryAdd(endpoint.Key, physical)) Assert.Equal(sessions[endpoint.Key], physical);
                if (endpoint == orders)
                {
                    using var context = new DbContext(new DbContextOptionsBuilder().UseSqlServer(connection).Options);
                    Assert.Equal(1, await context.Database.ExecuteSqlRawAsync(sql,
                        new SqlParameter("@id", id), new SqlParameter("@units", parameters.units)));
                }
                else Assert.Equal(1, await connection.ExecuteAsync(sql, parameters));
                updated++;
            }

            async Task RunScopes()
            {
                using var root = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled);
                ambientId = Transaction.Current!.TransactionInformation.LocalIdentifier;
                started = true;
                await Update(orders, "UPDATE dbo.orders SET requested=@units WHERE run_id=@id AND requested=0");
                using (var fulfillment = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
                {
                    await Update(stock, "UPDATE public.stock SET available=available-@units, reserved=reserved+@units WHERE run_id=@id AND available>=@units");
                    using (var allocation = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
                    {
                        await Update(billing, "UPDATE dbo.billing SET gross=@units*@unitPrice WHERE run_id=@id AND gross=0");
                        await Update(orders, "UPDATE dbo.orders SET reserved=requested WHERE run_id=@id AND requested=@units AND reserved=0");
                        allocation.Complete();
                    }
                    await Update(stock, "UPDATE public.stock SET packed=reserved, reserved=0 WHERE run_id=@id AND reserved=@units");
                    fulfillment.Complete();
                }
                using (var payment = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
                {
                    await Update(ledger, "UPDATE public.ledger SET receivable=@charge, postings=postings+1 WHERE run_id=@id AND postings=0");
                    using (var dispatch = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
                    {
                        await Update(billing, "UPDATE dbo.billing SET discount=@discount, paid=gross-@discount WHERE run_id=@id AND gross-@discount=@charge");
                        await Update(stock, "UPDATE public.stock SET shipped=packed, packed=0 WHERE run_id=@id AND packed=@units");
                        dispatch.Complete();
                    }
                    await Update(orders, "UPDATE dbo.orders SET shipped=reserved WHERE run_id=@id AND reserved=@units");
                    using (var settlement = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
                    {
                        const string settle = "UPDATE public.ledger SET cash=cash+@settlement, receivable=receivable-@settlement, postings=postings+1 WHERE run_id=@id AND receivable=@charge";
                        if (outcome == Outcome.LastUpdateFails)
                        {
                            // The caller catches the statement error. PostgreSQL must still veto prepare.
                            var ex = await Assert.ThrowsAsync<PostgresException>(() => Update(ledger, settle));
                            Assert.Equal(PostgresErrorCodes.CheckViolation, ex.SqlState);
                            Assert.Equal("ledger_receivable_nonnegative", ex.ConstraintName);
                        }
                        else
                        {
                            await Update(ledger, settle);
                            foreach (var endpoint in endpoints)
                            {
                                await using DbConnection connection = sources[endpoint.Key].CreateConnection();
                                connection.Open();
                                await AssertRow(connection, endpoint, id, endpoint.After);
                            }
                        }
                        await AssertBeforeDecision();
                        if (outcome != Outcome.IncompleteInnerScope) settlement.Complete();
                    }
                    payment.Complete();
                }
                root.Complete();
            }

            async Task AssertBeforeDecision()
            {
                Assert.Equal(outcome == Outcome.LastUpdateFails ? 9 : 10, updated);
                Assert.NotEqual(sessions[orders.Key].Session, sessions[billing.Key].Session);
                Assert.NotEqual(sessions[stock.Key].Session, sessions[ledger.Key].Session);
                var pending = owner.GetStatus(transactionId);
                Assert.Null(pending.Decision);
                Assert.Equal(endpoints.Select(e => e.Key).Order(), pending.Participants.Select(p => p.Resource).Order());
                Assert.Equal(4, pending.Participants.Select(p => p.Branch.Qualifier).Distinct().Count());
                Assert.All(pending.Participants, p => { Assert.Equal(transactionId, p.Branch.GlobalId); Assert.False(p.Acknowledged); });
                foreach (var endpoint in endpoints)
                {
                    await using var observer = endpoint.Observer();
                    await AssertRow(observer, endpoint, id, endpoint.Before);
                }
            }

            Assert.Null(Transaction.Current);
            if (outcome == Outcome.Commit) await RunScopes();
            else await Assert.ThrowsAsync<TransactionAbortedException>(RunScopes);
            Assert.Null(Transaction.Current);
            Assert.Equal(outcome switch
            {
                Outcome.Commit => new[] { "orders", "stock", "billing", "ledger" },
                Outcome.LastUpdateFails => new[] { "orders", "stock", "billing" },
                _ => Array.Empty<string>()
            }, prepared);
            var status = owner.GetStatus(transactionId);
            Assert.Equal(outcome == Outcome.Commit ? Decision.Commit : Decision.Rollback, status.Decision);
            Assert.True(status.Complete);
            Assert.All(status.Participants, p => Assert.True(p.Acknowledged));
            resolved = true;
            foreach (var endpoint in endpoints)
            {
                await using var observer = endpoint.Observer();
                await AssertRow(observer, endpoint, id, outcome == Outcome.Commit ? endpoint.After : endpoint.Before);
            }
        }
        finally
        {
            // Preserve the journal and unique fixture rows when ownership or a decision is unresolved.
            if (!started || resolved)
            {
                foreach (var endpoint in seeded)
                {
                    await using var db = endpoint.Observer();
                    await db.ExecuteAsync($"DELETE FROM {endpoint.Table} WHERE run_id=@id", new { id });
                }
                directory.Delete(recursive: true);
            }
        }
    }

    private static async Task AssertRow(DbConnection db, Endpoint endpoint, Guid id, int[] expected)
    {
        using var reader = await db.ExecuteReaderAsync($"SELECT {endpoint.Columns} FROM {endpoint.Table} WHERE run_id=@id", new { id }, commandTimeout: 5);
        Assert.True(reader.Read());
        Assert.Equal(expected, Enumerable.Range(0, reader.FieldCount).Select(reader.GetInt32).ToArray());
        Assert.False(reader.Read());
    }

    // Observe real prepared identifiers on independent sessions before returning each prepare vote.
    private sealed class ObservedResource(Endpoint endpoint, List<string> prepared) : IIsolatedTransactionResource
    {
        private readonly IIsolatedTransactionResource inner = endpoint.Resource();
        public string Key => inner.Key;
        public string RecoveryIdentity => inner.RecoveryIdentity;
        public ITransactionBranch Start(BranchId id, TimeSpan remaining) => throw new InvalidOperationException("Missing scope isolation.");
        public ITransactionBranch Start(BranchId id, TimeSpan remaining, System.Data.IsolationLevel isolation) =>
            new ObservedBranch(inner.Start(id, remaining, isolation), () =>
            {
                if (endpoint.IsSql)
                {
                    using var observer = XaResource.Open(endpoint.ConnectionString());
                    Assert.Contains(new XaXid(0x53515841, id.GlobalId.ToByteArray(), id.Qualifier.ToByteArray()), observer.Recover());
                }
                else
                {
                    using var observer = endpoint.Observer();
                    Assert.True(observer.ExecuteScalar<bool>(
                        "SELECT EXISTS (SELECT FROM pg_prepared_xacts WHERE gid=@gid AND database=current_database())",
                        new { gid = $"sqlxa_{id.GlobalId:N}_{id.Qualifier:N}" }));
                }
                prepared.Add(Key);
            });
        public void Resolve(BranchId id, Decision decision) => inner.Resolve(id, decision);
    }

    private sealed class ObservedBranch(ITransactionBranch inner, Action observe) : ITransactionBranch
    {
        public DbConnection Connection => inner.Connection;
        public PrepareVote Prepare()
        {
            var vote = inner.Prepare();
            if (vote == PrepareVote.Prepared) observe();
            return vote;
        }
        public void EndForRollback() => inner.EndForRollback();
        public void Dispose() => inner.Dispose();
    }

    private sealed record Endpoint(string Key, string Database, string Login, string Table, string Columns, int[] Before, int[] After, bool IsSql)
    {
        public string ConnectionString()
        {
            var name = $"SQLCLIENT_XA_NESTED_{Key.ToUpperInvariant()}";
            var cs = Environment.GetEnvironmentVariable(name) ?? throw new InvalidOperationException($"Set {name} for {Database}.");
            if (IsSql)
            {
                var sql = new SqlConnectionStringBuilder(cs) { Pooling = false, Enlist = false };
                Assert.Equal(Database, sql.InitialCatalog);
                Assert.Equal(Login, sql.UserID);
                return sql.ConnectionString;
            }
            var pg = new NpgsqlConnectionStringBuilder(cs) { Pooling = false, Enlist = false };
            Assert.Equal(Database, pg.Database);
            Assert.Equal(Login, pg.Username);
            return pg.ConnectionString;
        }

        public DbConnection Observer() => IsSql ? new SqlConnection(ConnectionString()) : new NpgsqlConnection(ConnectionString());
        public IIsolatedTransactionResource Resource() => IsSql ? new SqlServerResource(Key, ConnectionString()) : new PostgresResource(Key, ConnectionString());
    }
}
