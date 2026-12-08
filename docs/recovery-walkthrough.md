# Recover a decision after the writer stops

This exercise uses a real SQL Server branch, a PostgreSQL prepared transaction and a local SQLite journal. The writer deliberately kills its own process. You can then start a second process, inspect the decision and verify the business rows from independent sessions.

## Before running the writer

Use two dedicated databases. Follow the [setup guide](sqlserver-configuration.md) to create the probe and outcome tables. Supply `SQLCLIENT_XA_TEST_CONNECTION` for `SqlClientXaTest` and `SQLCLIENT_XA_POSTGRES_CONNECTION` for `sqlclient_xa_test` in your local environment. The sample reads these variables directly. The opt-in flags in the setup guide apply to the xUnit suites.

From the repository root, create a fresh journal path and marker. The commands below use a POSIX shell and Python 3. Keep this shell open across both invocations.

```sh
workdir="$(mktemp -d)"
journal="$workdir/transactions.db"
marker="$(python3 -c 'import uuid; print(uuid.uuid4())')"
printf 'Journal %s\nMarker %s\n' "$journal" "$marker"
dotnet build samples/XASharp.Samples.CrashRecovery -c Release
```

## Lose a commit acknowledgement

```sh
dotnet run --no-build --project samples/XASharp.Samples.CrashRecovery -c Release -- write "$journal" "$marker" sql-delivered
```

The writer prints a global transaction ID, then `Crash checkpoint sql-delivered`. Process termination at that line is expected. At this point the commit decision is on disk and SQL Server has received it. The journal still needs acknowledgement. Keep the original journal, endpoint identities and participant evidence together.

```sh
dotnet run --no-build --project samples/XASharp.Samples.CrashRecovery -c Release -- recover "$journal"
```

Look for the original transaction ID followed by `Commit complete=True`. Run the same recovery command again. A completed transaction produces no pending entry. If a pass reports `complete=False`, the sample prints a participant error and exits with status 1. Correct the reported availability or configuration problem and repeat recovery for the same journal.

## Check the rows independently

In a **new connection to each database**, replace `<marker-guid>` below with the marker printed by the shell. The global transaction ID identifies the journal entry. The marker identifies the business rows.

SQL Server, in `SqlClientXaTest`

```sql
SELECT COUNT(*) AS matching_rows
FROM dbo.SqlClientXaProbe
WHERE Id = CONVERT(uniqueidentifier, '<marker-guid>');
```

PostgreSQL, in `sqlclient_xa_test`

```sql
SELECT count(*) AS matching_rows
FROM public.sqlclient_xa_probe
WHERE id = '<marker-guid>'::uuid;
```

Both counts should be **1** after completed commit. To exercise presumed rollback, repeat the exercise with a **fresh journal and marker**, replacing `sql-delivered` with `all-prepared`. The writer stops after both prepare votes and before the global commit decision. Recovery should print `Rollback complete=True`, and both counts should be **0**. The [integration tests](../tests/XASharp.IntegrationTests/CoordinatorRecoveryTests.cs) also exercise crashes before enlistment completes and after each database receives phase two.

## Interpreting other results

| Observation | Meaning and next action |
| --- | --- |
| A participant is prepared and the original journal is available | Identify the global transaction and let the exclusive owner recover from that journal. Prepared participants can hold locks until phase two. |
| The journal records commit and reports `Complete == false` | Acknowledgements are outstanding. Preserve the decision and retry delivery using the original global and branch IDs. |
| A raw XID is absent from the SQL Server recovery scan | Both commit and rollback can remove it. For a tracked branch, query the retained registration and marker in its original database. [Outcome meanings](recovery-protocol.md#querying-a-completed-sql-server-branch) |
| Restart cannot open the original journal | Check the path, storage and exclusive owner. Keep journal creation disabled during recovery. A new empty journal cannot supply the old decision. |

[Coordinator decision rules](transaction-coordinator.md#decisions-and-recovery) · [Storage and ownership limits](transaction-coordinator.md#storage-and-ownership-limits)
