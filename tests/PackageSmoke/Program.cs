using XASharp;
using XASharp.Http;
using XASharp.PostgreSql;
using XASharp.SqlServer;
using XASharp.SqlServer.Xa;
using XASharp.SystemTransactions;

var journal = Path.Combine(args[0], "consumer.db");
var sql = new SqlServerResource("orders", "Server=localhost;Database=orders");
var pg = new PostgresResource("ledger", "Host=localhost;Database=ledger");
using var http = new HttpTransactionResource("remote", new Uri("https://ledger.invalid/xa"), "ledger", "test-token");
Guid id;
using (var coordinator = new TransactionCoordinator(journal, [sql, pg, http]))
{
    var adapter = new TransactionScopeAdapter(coordinator, TimeSpan.FromSeconds(30));
    using var source = adapter.CreateDataSource("orders");
    using var connection = source.CreateConnection();
    if (connection is not ScopeConnection || XaXid.Create().GlobalId.Length == 0)
        throw new InvalidOperationException("The packaged scope or XA branch API is unavailable.");

    using var tx = coordinator.Begin(TimeSpan.FromSeconds(30));
    id = tx.Id;
    tx.Commit();
}

using var restarted = new TransactionCoordinator(journal, [sql, pg, http], createJournalIfMissing: false);
var status = restarted.GetStatus(id);
if (status.Decision != Decision.Commit || !status.Complete || restarted.RecoverPending().Count != 0)
    throw new InvalidOperationException("The packaged coordinator failed to reopen its committed journal.");
Console.WriteLine("Installed the single XASharp package and verified the durable decision.");
