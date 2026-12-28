# Recovering a branch

Retain the SQL Server instance identity, format ID, global ID, branch qualifier and intended decision outside the client process. The basic sample accepts a marker GUID to reconstruct its own test XID. The optional [transaction coordinator](transaction-coordinator.md) persists the participant roster and decision and can deliver phase two after restart.

1. A successful Prepare with vote 0 leaves the branch prepared. Vote 3 means the resource voted read-only and needs no phase-two call.
2. A fresh control connection opens master on the same instance and calls Recover. The one-shot scan requests both the start and end flags. XA may also return branches belonging to other applications. Match the entire XID before acting.
3. Send Commit with the one-phase flag clear, or Rollback, in accordance with the recorded decision. The absence of an XID is insufficient to infer which outcome occurred.
4. A connection loss during Prepare or Commit can hide a completed server operation. Preserve the original XID, phase and diagnostic. Reconnect and reconcile against the participant and the decision record. An automatic compensating rollback after an uncertain commit can split the outcome.
5. Use Forget only for a known heuristic outcome that has already been reconciled. It is separate from normal resolution.

## Querying a completed SQL Server branch

For branches that need a durable answer after a lost commit acknowledgement, install [the two outcome tables](../sql/branch-outcomes.sql) in the business database. Grant the application SELECT and INSERT on both, and DELETE as well if a coordinator [purges finished transactions](transaction-coordinator.md#purge-finished-transactions). Use a new full XA XID for each branch and retain it with the identity of its database. Tracking is opt-in and adds writes even to otherwise read-only work.

```csharp
var xid = XaXid.Create();
using var rm = XaResource.Open(connectionString);
var data = rm.StartTracked(xid, out long sqlTransactionId);
// Execute the business commands on data, then use the normal End/Prepare/Commit protocol.
// On a fresh connection after a lost reply or application restart:
var outcome = XaBranchOutcomes.Read(connectionString, sqlTransactionId);
// The full XA identifier is also supported.
var outcomeByXid = XaBranchOutcomes.Read(connectionString, xid);
```

Before exposing the data connection, StartTracked inserts a commit marker inside the branch and obtains the server's `CURRENT_TRANSACTION_ID()`. Once that insert is acknowledged, a second connection durably registers the full XID and numeric SQL ID in autocommit mode. The registration survives rollback. If tracking fails before registration completes, StartTracked attempts cleanup and withholds the data connection.

| Read result | Evidence in the original writable database |
| --- | --- |
| Committed | A retained registration and its matching commit marker are visible to an independent locking read. The marker committed with the business writes. |
| RolledBack | A locking read finds a registration and no commit marker. A numeric registration identifies a branch whose marker was inserted and later undone. A null-ID registration reserves the XID for a recorded rollback before registration completed. |
| Unknown | The marker is still locked, no registration was found, the numeric ID is ambiguous, or the stored identifiers disagree. Use XA Recover to check for a prepared branch. A database access error also leaves the outcome unresolved and propagates to the caller. |

The reader uses a single statement with serializable key locking and a zero lock wait. This matters with read-committed snapshot enabled, where a regular SELECT can see an older version while the XA branch is prepared. An unrelated lock can also yield Unknown. Retry the observation when the participant is available. Reading status does not issue a phase-two decision.

For a journal-owned tracked XID with a durable rollback decision, the SQL Server adapter calls `RollbackTracked(xid)`. It sends the XA rollback first. After an acknowledgement or XAER_NOTA it checks both tables, atomically inserting a null-ID registration only when the registration and marker keys are both free. This uses serializable update locks even when the database uses row versioning. The registration primary key rejects any delayed start for the same XID before a connection reaches the application. An early reservation can be looked up by full XID only. A locked or orphaned marker keeps recovery pending, and a matching committed marker preserves the original commit result. [SQL Server locking hints](https://learn.microsoft.com/en-us/sql/t-sql/queries/hints-transact-sql-table).

Use this operation only for a unique XID allocated to tracked work by the original coordinator. The evidence depends on intact tables in the original database. Use the read-only `Read` methods when investigating a transaction whose decision or owner is unknown. Raw XA branches do not participate in registration.

Keep an early rollback reservation as long as an old writer could retry that XID. Deleting it would allow the registration primary key to be used again. Rows are retained until the coordinator [purges a complete transaction](transaction-coordinator.md#purge-finished-transactions). A directly managed branch keeps them until you delete them.

Keep both records protected from edits. Retain every registration and its marker throughout the recovery and retry window. If you implement cleanup, delete both records of a resolved branch in one transaction. Removing only a committed marker would destroy the evidence and could turn a commit into an apparent rollback. A restored point-in-time copy, lagging replica, or another instance cannot establish the outcome of the original branch. Use numeric IDs only for retained, tracked attempts in the same database history, and use the full XID for unambiguous correlation. Each participant in a multi-database transaction has its own outcome.

SQL Server exposes the current session's numeric ID and the DTC UOW for an active distributed transaction. A finished transaction can disappear from the active DMV after either outcome. The Change Tracking commit view covers tracked-table changes and has a retention window. Microsoft also documents application transaction tracking for commit verification in EF Core. [CURRENT_TRANSACTION_ID](https://learn.microsoft.com/en-us/sql/t-sql/functions/current-transaction-id-transact-sql), [active transactions](https://learn.microsoft.com/en-us/sql/relational-databases/system-dynamic-management-views/sys-dm-tran-active-transactions-transact-sql), [Change Tracking commit table](https://learn.microsoft.com/en-us/sql/relational-databases/system-dynamic-management-views/change-tracking-sys-dm-tran-commit-table) and [EF Core transaction commit verification](https://learn.microsoft.com/en-us/ef/core/miscellaneous/connection-resiliency#transaction-commit-failure-and-the-idempotency-issue).

## Outcome of a last resource

A last resource has no prepared branch to look up. Its evidence is the marker that committed with the caller's own transaction.

| What stopped | What the next owner finds | Result |
| --- | --- | --- |
| Before or during prepare | No decision, no marker | Reserve the rollback, roll back every branch |
| After the last prepare, before the local commit | No decision, no marker | Reserve the rollback, roll back every branch |
| After the local commit, before the decision was journaled | No decision, **a committed marker** | Record commit and deliver it |
| While the server still runs the local commit | The marker is locked | No decision. Ask again |
| After the decision was journaled | Decision present | Finish delivery. The last resource is not contacted again on commit |

Recovery compares the journaled identity before it asks, so a different server, database or table name cannot answer for the original one. This check guards each participant on its own. If only a prepared branch is configured differently, the last resource still decides, and the decision waits in the journal until that branch is configured as before. The reservation is the same row that fences a late start of an ordinary branch.

## Repeating the SQL Server restart probe

Choose a new GUID and use it as the marker for both commands. The first process writes the marker, prepares the branch and exits. Restart only the dedicated test instance, preserving its database and DTC state. Wait for login readiness, then run the second command. Its recovery scan must contain the exact XID before it commits. Verify one matching row from a new connection.

```sh
dotnet run --project samples/XASharp.Samples.BasicXaTransaction -c Release -- --prepare-only "$marker"
# Restart the dedicated SQL Server and wait for it to accept connections.
dotnet run --project samples/XASharp.Samples.BasicXaTransaction -c Release -- --commit-recovered "$marker"
```

```sql
SELECT Id FROM dbo.SqlClientXaProbe WHERE Id = @marker;
```

The separate xUnit crash test kills the writer process after it signals Prepare and before any phase-two command. The parent uses new connections for recovery and row verification.
