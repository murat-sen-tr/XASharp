# Coordinating SQL Server and PostgreSQL

`XASharp` owns the transaction ID, participant list and commit decision. It uses a local SQLite journal. The SQL Server adapter uses SqlClient XA and the PostgreSQL adapter uses Npgsql prepared transactions. An application using just the seven SQL Server XA operations can reference `XASharp.SqlServer.Xa` independently.

## Application usage

Install the [participant tables](sqlserver-configuration.md) first. Keep the journal in a private persistent directory on a local filesystem. Give each resource a stable name and connection string pointing to the original writable database. The journal stores the name, endpoint and database identity. Supply credentials through application configuration on each startup.

```csharp
using XASharp;
using XASharp.SqlServer;
using XASharp.PostgreSql;

using var coordinator = new TransactionCoordinator(journalPath, [
    new SqlServerResource("orders", sqlConnectionString),
    new PostgresResource("ledger", pgConnectionString)
]);
using var tx = coordinator.Begin(TimeSpan.FromSeconds(30));
using (tx.Enter())
{
    using (var orders = coordinator.Rent("orders"))
        await WriteOrderAsync(orders.Connection);
    using (var ledger = coordinator.Rent("ledger"))
        await WriteLedgerAsync(ledger.Connection);
}
tx.Commit();
```

The application supplies the two write methods. The ambient context flows across `await`. Repeated leases of the same resource in one transaction return its original physical connection. Two callers cannot simultaneously lease that connection. Release readers, commands and the lease before completion. Use the borrowed connection only within the lease and keep it open. A caller that closes and reopens it can execute work outside the branch. The coordinator vetoes the original transaction when it detects a disconnect.

EF Core can accept the borrowed connection via `UseSqlServer(lease.Connection)`. Keep ownership with the lease and set `db.Database.AutoTransactionBehavior = AutoTransactionBehavior.Never` for this unit of work. Dapper can use the same open connection directly. Do not issue local transaction commands or enable a retry strategy that replays a business operation. If application code catches a failure and continues, call `tx.SetRollbackOnly(reason)` when that failure invalidates the unit of work.

## Decisions and recovery

| Last durable fact when the owner stops | Recovery action |
| --- | --- |
| Participant roster exists, decision absent | The new exclusive owner records rollback and contacts every outstanding participant. This also covers a crash after the last prepare vote. |
| Commit recorded, some or all acknowledgements absent | Deliver commit for the exact outstanding branch IDs. An adapter reconciles a missing branch using its durable outcome records. |
| Rollback recorded, acknowledgements absent | Deliver rollback, reconcile missing branches and retain any inconclusive result for retry. |
| A [last resource](#let-an-open-local-transaction-decide) is enlisted, decision absent | Read its marker first. A committed marker means commit, a missing one is fenced and means rollback. While it is locked or unreachable, the decision stays open and the error is reported. |
| Decision recorded and all participants acknowledged | The journal reports complete. A subsequent scan skips the transaction. |

Enlistment is journaled before starting each branch. Commit is recorded only after all participants vote prepared or read-only. A read-only vote releases that participant from phase two. SQL Server and PostgreSQL tracking both write a marker, so the supplied adapters normally have work to prepare. Once a decision is durable, every retry uses it. Participants can make committed changes visible at different times while phase two is being delivered.

`Commit()` returns after all participants confirm. A failed prepare, application veto or expired deadline yields an exception after confirmed rollback. `RecoveryRequiredException` carries the global transaction ID when completion is uncertain. Keep that ID and query `coordinator.GetStatus(id)`. A durable `Decision.Commit` with `Complete == false` means delivery or verification is still pending. A client that can lose its connection to the application should retain a business operation ID linked to the coordinator ID before submitting work. Replaying the writes with a fresh ID can duplicate them.

On restart, open the original journal using `createJournalIfMissing: false`. Missing or uninitialized storage must be investigated. Call `RecoverPending()` for a single pass or host `RunRecoveryAsync(interval, observe, stoppingToken)` in a background service. Inspect each result's `Errors` and `Status.Complete`. The service retries outstanding deliveries, including after resource outages. Exceptions accessing the journal itself propagate to the host. For shutdown, return leases, finish active transactions, cancel and await the recovery loop, then dispose the coordinator.

SQL Server checks its registration and commit marker when a commit acknowledgement is missing. On a recorded rollback, the adapter sends XA rollback. After success or XAER_NOTA, it can reserve the XID with a null SQL transaction ID if both participant records are absent. A delayed tracked start then fails registration before application code can use its connection. This covers a writer lost between journaling the enlistment and publishing its SQL registration. A locked key, orphaned commit marker or conflicting outcome leaves the delivery outstanding. [SQL Server outcome queries](recovery-protocol.md#querying-a-completed-sql-server-branch).

PostgreSQL inserts its commit marker inside the branch. On rollback, the adapter inserts an abort marker for the exact branch, whether or not it found the GID. Rolling back a prepared branch removes the branch's own marker, so the abort marker is what stops a delayed duplicate. A unique-key conflict with a delayed insert serializes the two operations. On an unresolved lock or contrary evidence it reports the delivery as outstanding. Keep both participants' records for the entire recovery window; [purging](#purge-finished-transactions) removes them only after the transaction is complete. [PostgreSQL prepared transactions](https://www.postgresql.org/docs/current/sql-prepare-transaction.html).

The deadline controls the decision up to the end of prepare. An idle transaction rolls back on expiry. A borrowed connection is allowed to finish its command and return its lease before rollback. Set database command timeouts separately. A durable commit survives expiration and is retried until confirmed.

## Let an open local transaction decide

Most units of work touch one database. Start with an ordinary local transaction and involve the coordinator only when a second database joins. The first transaction then becomes the **last resource**: every other participant prepares, and its single commit decides the outcome for all of them.

```csharp
await using var orders = new SqlConnection(sqlConnectionString);
await orders.OpenAsync();
var local = (SqlTransaction)await orders.BeginTransactionAsync();
await WriteOrderAsync(orders, local);

// Only now does the operation need the ledger database as well.
using var tx = coordinator.Begin(operationId, TimeSpan.FromSeconds(30), IsolationLevel.ReadCommitted);
tx.EnlistLast("orders", orders, local);
using (var ledger = tx.Rent("ledger"))
    await WriteLedgerAsync(ledger.Connection);
tx.Commit();
```

`Begin(id, timeout, isolation)` takes a unique ID chosen by the caller and applies the isolation level to every branch the coordinator starts. A repeated ID is refused. `EnlistLast` journals the participant and writes the outcome marker inside the caller's transaction. From then on the coordinator owns the connection and the transaction, even if writing the marker failed. Use the connection through `Rent`, and never commit or roll it back directly. A call that fails before the participant is journaled, for example because the transaction is already finished, the resource is unknown or the journal cannot be written, leaves the connection with you. One transaction accepts one last resource. `SqlServerResource` and `PostgresResource` support both roles.

`Commit()` runs in this order: prepare every branch, check that the local transaction is alive and still carries its marker, commit it, journal the decision, deliver phase two. The commit of the last resource is the decision. If its reply is lost, the coordinator closes that session and reads the marker over a new one. If the marker cannot be read, `Commit()` throws `RecoveryRequiredException` without recording a decision, and `RecoverPending()` keeps asking.

- The connection must use the same server and database as the registered resource. The adapters check the database name.
- The last resource needs the same outcome tables and permissions as a branch. It does not use a prepared transaction or XA.
- PostgreSQL acknowledges `COMMIT` of a failed transaction without an error, which is why the marker is checked first. The adapter also turns `synchronous_commit=off` on again for that commit. SQL Server databases with `DELAYED_DURABILITY = FORCED` are refused. Both settings could lose a decision that the other participants already followed.
- The local transaction must be the only level. A `BEGIN TRANSACTION` sent as SQL on the same SQL Server session leaves a second level open, so enlistment or the commit is refused and everything rolls back.
- Do not run the local SQL Server transaction under `SNAPSHOT` isolation. It cannot see the registration that is published after its snapshot, so the commit is refused and rolled back.

## Purge finished transactions

The journal and the outcome tables grow with every transaction until you purge them. Call `PurgeCompleted` from the process that owns the journal, for example once an hour next to the recovery loop:

```csharp
foreach (var result in coordinator.PurgeCompleted(TimeSpan.FromDays(7), maxTransactions: 1000))
    if (result.Errors.Count > 0) logger.LogWarning("Purge of {Id} postponed: {Errors}", result.Status.Id, result.Errors);
```

- **What qualifies.** Only a transaction that has a decision, every participant acknowledged, a deadline older than the retention period and a completion at least that old. Completion counts from the first `PurgeCompleted` call that observes it, so the first call after an upgrade or a long pause deletes nothing it has not seen before. Undecided transactions, decisions that still wait for delivery and transactions in progress in this process are never touched.
- **Order.** Each participant forgets its evidence first: SQL Server deletes the branch's registration and commit marker in one transaction, PostgreSQL deletes its outcome row. The journal record goes only after every participant succeeded. If the process dies in between, the record is still complete and the next call repeats the deletes, which succeed when nothing is left.
- **Failures.** A participant that fails keeps its transaction in the journal and is reported in that transaction's `Errors`. Its other transactions are not attempted again in the same call. Other targets carry on, and a later call retries. A transaction with a resource that is not an `IForgettableResource`, such as an HTTP participant, is skipped and stays. A resource that is missing or registered under another identity is reported like a failure, once per call for each such identity. Transactions recorded under the current identity are still purged.
- **Limit.** `maxTransactions` bounds the transactions attempted per call, oldest first. Skipped transactions do not count.
- **Afterwards.** `GetStatus` throws `KeyNotFoundException` for a purged ID, and `Begin(id, …)` accepts that ID again. Answer status questions about an operation within the retention period. The journal file keeps its size; SQLite reuses the freed pages.
- **Permissions.** The application needs DELETE on the outcome tables in addition to SELECT and INSERT.
- **Retention.** A rollback marker fences a delayed write of the same branch. Every such write comes from the owning process, which holds the journal, so a purged marker cannot be raced by a live writer once the transaction is complete and past its deadline. Keep the retention period well above the transaction timeout and above how long you might need to investigate an outcome; days rather than minutes.

## Storage and ownership limits

One process owns one journal at a time. It holds the adjacent `.owner` file open exclusively and uses SQLite exclusive locking, a rollback journal, `synchronous=EXTRA` and full filesystem synchronization where available. Leave the ownership file and SQLite sidecars in place. Use the same canonical path and storage after restart. Preserve the participants and journal as a consistent recovery set. A lost disk, stale journal restore, participant replacement behind an unchanged endpoint, concurrent access via different filesystem aliases and failover across machines are outside the verified protocol. Completed records stay until [purged](#purge-finished-transactions). Opening a journal from 0.1.0-preview.4 or earlier adds a column in place; preview.4 can still open the upgraded file. Do not return to an earlier version while work is pending: it does not know last resources and would presume rollback. [SQLite synchronization modes](https://www.sqlite.org/pragma.html#pragma_synchronous).

## System.Transactions evaluation

Reference `XASharp.SystemTransactions` and share one `TransactionScopeAdapter` for the coordinator. The first open in a standard .NET scope registers a local promotable single-phase participant. The participant represents the entire coordinator to .NET. Internally, the coordinator prepares every database branch and writes one durable decision before sending phase two. Linux clients use the local .NET transaction manager, SQL Server XA and PostgreSQL prepared transactions. [Promotable single-phase enlistment](https://learn.microsoft.com/en-us/dotnet/api/system.transactions.transaction.enlistpromotablesinglephase?view=net-10.0).

```csharp
using System.Transactions;
using XASharp.SystemTransactions;

var adapter = new TransactionScopeAdapter(coordinator, TimeSpan.FromMinutes(1));
using var ordersSource = adapter.CreateDataSource("orders");
using var ledgerSource = adapter.CreateDataSource("ledger");
Guid id;
using (var root = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
{
    await using (var orders = ordersSource.CreateConnection())
    {
        await orders.OpenAsync();
        await WriteOrderAsync(orders);
    }
    id = adapter.CurrentTransactionId!.Value;
    using (var child = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
    {
        await using (var ledger = ledgerSource.CreateConnection())
        {
            await ledger.OpenAsync();
            await WriteLedgerAsync(ledger);
        }
        child.Complete();
    }
    root.Complete();
}
var status = coordinator.GetStatus(id);
```

Configure a `DbDataSource` per registered resource at startup and inject it into the code that performs the writes. `CreateConnection()` returns a closed `ScopeConnection`. You can also construct it as `new ScopeConnection(adapter, "orders")`. Both `Open()` and `OpenAsync()` join the transaction current at open time. Opening without an active scope throws. The coordinator disables provider enlistment on its physical sessions. Directly constructed SqlClient or Npgsql connections follow their own provider settings.

Close readers and logical connections before leaving the owning scope. Closing releases the logical lease. Reopening in the same transaction reuses that resource's branch. Reopening after the transaction ends binds to the new ambient transaction. Disposal retires the logical connection. A connection left open when the root tries to commit vetoes the transaction. Dispose it to release the branch for rollback.

Nested `Required` scopes share one transaction across awaits. Omitting any required `Complete()` aborts it. `RequiresNew` creates an independent transaction and `Suppress` suspends access to the outer branches. `Complete()` casts the scope's vote. Disposal of the root asks the participant for the outcome. An aborted commit attempt raises `TransactionAbortedException`. If the durable decision cannot be determined, the participant reports in-doubt. Keep the global ID to query the journal and run recovery. A durable commit with a lost phase-two acknowledgement is reported as committed to .NET while `GetStatus(id).Complete` stays false until recovery confirms delivery.

The adapter supports the default `Serializable` isolation and explicit `ReadCommitted`, applied on each database branch. The scope timeout and the coordinator's branch timeout can each cause rollback before the decision. Branch start is currently synchronous, including when reached through `OpenAsync()`. Use one logical connection at a time per resource. Open it before creating commands or passing it to Dapper or EF Core. Closing it retires its commands and readers. The caller controls the transaction with `TransactionScope`. Leave `DbCommand.Transaction` unset. Explicit `BeginTransaction()` and `CommandBehavior.CloseConnection` are unsupported. If a statement error is caught and the database can still commit, omit `Complete()` to veto the unit of work.

This adapter needs the single durable owner slot. External promotion is unsupported. The independent `coordinator.Begin(...)` API continues to reject an ambient transaction. Suppressing the ambient scope around an independent operation gives it its own lifetime.

A subordinate resource manager for an external coordinator would need a stable resource-manager identity, durable enlistment and storage of `PreparingEnlistment.RecoveryInformation()` before acknowledging prepare. On restart it would reenlist with the superior, obey its decision and signal completion of recovery. A volatile enlistment does not provide that restart contract. Windows promotion and recovery would need end-to-end testing before exposing such an adapter. [Durable enlistment](https://learn.microsoft.com/en-us/dotnet/api/system.transactions.transaction.enlistdurable), [reenlistment](https://learn.microsoft.com/en-us/dotnet/api/system.transactions.transactionmanager.reenlist) and [recovery completion](https://learn.microsoft.com/en-us/dotnet/api/system.transactions.transactionmanager.recoverycomplete).

## Reproduce a crash

Configure both dedicated test databases and supply the test connection strings in the environment. Choose a unique marker and a persistent writable journal path. The writer below intentionally kills its own process after SQL Server applies commit and before the coordinator records its acknowledgement. The second invocation uses the same journal and endpoints.

```sh
dotnet run --project samples/XASharp.Samples.CrashRecovery -c Release -- write "$journal" "$marker" sql-delivered
dotnet run --project samples/XASharp.Samples.CrashRecovery -c Release -- recover "$journal"
```

A completed recovery prints the transaction ID, decision and `complete=True`. An incomplete pass prints the resource error and exits with status 1. Repeating the recovery after completion produces no pending entries. The integration suite additionally checks the exact marker rows on both databases. [Executable sample](../samples/XASharp.Samples.CrashRecovery/Program.cs) and [cross-database tests](../tests/XASharp.IntegrationTests/CoordinatorRecoveryTests.cs).
