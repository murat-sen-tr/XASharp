# Running the probes

Use a standalone, XA-enabled SQL Server and an explicitly dedicated database named `SqlClientXaTest`. The test suite uses unique marker rows. The sample leaves a committed marker. The XA recovery scan is instance-wide.

## SQL Server

### Sessions and connections

A SQL Server branch uses three sessions. The data session runs the application's work inside the XA branch. It is always new and unpooled, because a pooled one could hand an unfinished branch to the next borrower. The control session on `master` drives the XA procedures, and an observer session publishes and reads the outcome registration. Both come from SqlClient pools of their own. Their application name is yours with ` [XASharp control]` or ` [XASharp observer]` appended, shortened to 128 characters, which keeps them apart from your own pools and identifies them in `sys.dm_exec_sessions.program_name`.

A new control or observer session opens only when its pool has no idle one: on first use, for each additional concurrent branch, after SqlClient's idle cleanup has closed idle sessions (a few minutes, depending on the SqlClient version and its idle-timeout switch), and after XASharp cleared the pool because a session failed. SqlClient opens the sessions of one pool one after another, so while one caller is logging in, the others open sessions of their own outside the pool, with the same application name, and close them after use. The pool therefore grows by one session at a time under a burst. Between bursts, expect up to one idle control session per concurrently active branch for each server and login, and up to one idle observer session per concurrent outcome call for each database. A pooled session is reset when it is handed out again, so it carries no settings or transaction from its previous use. [SqlClient connection pooling](https://learn.microsoft.com/en-us/sql/connect/ado-net/sql-server-connection-pooling)

Enable XA in MSDTC on a Windows server. On SQL Server for Linux, configure the RPC endpoint mapper and DTC listener for the deployment. The isolated Linux test used RPC port 135 and DTC port 51999 inside the SQL Server container. Only the SQL port was published on host loopback. [Microsoft JDBC XA configuration](https://learn.microsoft.com/en-us/sql/connect/jdbc/understanding-xa-transactions) and [MSDTC on Linux](https://learn.microsoft.com/en-us/sql/linux/configure/distributed-transactions).

On SQL Server 2017 CU16 or later with the built-in components, an administrator runs the following in the test instance. `GO` separates client-side batches.

```sql
USE master;
GO
EXEC dbo.sp_sqljdbc_xa_install;
GO
CREATE DATABASE SqlClientXaTest;
GO
USE SqlClientXaTest;
GO
CREATE TABLE dbo.SqlClientXaProbe (Id uniqueidentifier NOT NULL PRIMARY KEY);
GO
```

For an existing test login named `xa_probe`, create user mappings and grant access as follows. The tests use the login's own credentials.

```sql
USE master;
CREATE USER xa_probe FOR LOGIN xa_probe;
ALTER ROLE SqlJDBCXAUser ADD MEMBER xa_probe;
GO
USE SqlClientXaTest;
CREATE USER xa_probe FOR LOGIN xa_probe;
GRANT SELECT, INSERT, DELETE ON dbo.SqlClientXaProbe TO xa_probe;
GO
```

Set `SQLCLIENT_XA_TEST_CONNECTION` through your local secret environment with an explicit `Database=SqlClientXaTest`. Set `SQLCLIENT_XA_TESTS=1` to opt in. Missing or incorrect configuration after opt-in fails the SQL cases. A normal sample run uses the same connection variable.

For a new tracked participant, install [branch-outcomes.sql](../sql/branch-outcomes.sql) in the business database. If the two outcome tables already exist with a nonnullable registration ID, quiesce XA writers and apply [upgrade-branch-registration.sql](../sql/upgrade-branch-registration.sql) before deploying the updated coordinator. The upgrade makes only the registration ID nullable and rebuilds its lookup index in one transaction. The existing registrations, commit markers and permissions are retained. The application needs SELECT and INSERT on both tables, and DELETE as well if the coordinator [purges finished transactions](transaction-coordinator.md#purge-finished-transactions).

### Other table names

The scripts create `dbo.XaBranchRegistration` and `dbo.XaBranchCommit`, or `public.xa_branch_outcome` on PostgreSQL. To follow another naming standard, create the schema and set the names in the session that runs the unchanged script. Use `schema.table` with ASCII letters, digits and underscores.

```sql
-- SQL Server, before branch-outcomes.sql in the same session
EXEC sp_set_session_context N'xasharp.registration_table', N'ops.XaBranchRegistration';
EXEC sp_set_session_context N'xasharp.commit_table', N'ops.XaBranchCommit';
```

```sql
-- PostgreSQL, before the postgres-*.sql scripts in the same session. Names keep their case.
SET xasharp.outcome_table = 'ops.xa_branch_outcome';
SET xasharp.request_table = 'ops.xa_http_request';
SET xasharp.reply_table = 'ops.xa_http_reply';
```

Pass the same names when the application starts.

```csharp
new SqlServerResource("orders", sqlConnectionString, new XaOutcomeTables("ops.XaBranchRegistration", "ops.XaBranchCommit"));
new PostgresResource("ledger", pgConnectionString, "ops.xa_branch_outcome");

var tables = new PostgresHttpTables("ops.xa_branch_outcome", "ops.xa_http_request", "ops.xa_http_reply");
new PostgresHttpParticipant(identity, pgConnectionString, token, tables);
new HttpTransactionResource("ledger", endpoint, tables.Identify(identity), token); // In the calling service.
```

A name other than the default becomes part of the resource's recovery identity. Finish all pending work before changing it. An HTTP participant with other names answers `409` until the calling service uses the same `Identify` result. This keeps a renamed participant from repeating work that it can no longer see.

```sh
dotnet test tests/XASharp.IntegrationTests -c Release
dotnet run --project samples/XASharp.Samples.BasicXaTransaction -c Release
```

## PostgreSQL participant

For mixed-database tests, use a dedicated PostgreSQL database named `sqlclient_xa_test`, configure `max_prepared_transactions` for the maximum simultaneous prepared branches and create the test table. The same PostgreSQL role prepares and resolves its branch. The disposable PostgreSQL 18.3 instance used a value of 16. [PostgreSQL prepared transactions](https://www.postgresql.org/docs/current/sql-prepare-transaction.html).

```sql
CREATE TABLE public.sqlclient_xa_probe (id uuid PRIMARY KEY);
```

For the coordinator cases, also install [branch-outcomes.sql](../sql/branch-outcomes.sql) on SQL Server and [postgres-branch-outcomes.sql](../sql/postgres-branch-outcomes.sql) on PostgreSQL. Grant the application role SELECT, INSERT and DELETE on all outcome tables (DELETE is for the purge cases), and SELECT, INSERT and DELETE on the two test marker tables. Preserve the outcome rows across restarts.

Set `SQLCLIENT_XA_POSTGRES_TESTS=1` and `SQLCLIENT_XA_POSTGRES_CONNECTION` alongside the SQL Server settings. Run the same integration test command. The mixed cases check the outcome in each database. The coordinator tests launch and terminate dedicated child processes and reopen their temporary journals.

## TransactionScope

Each Microsoft test method is mapped to the local driver or coordinator behavior it exercises in the [TransactionScope test map](transactionscope-test-map.md). Use `--filter Subject=TransactionCoordinator` in either test project containing coordinator tests to run cases that invoke the coordinator.

Use the SQL Server settings above to run the scope tests. Enable the PostgreSQL settings as well to include the two coordinator cases. From the repository root run

```sh
dotnet test tests/XASharp.IntegrationTests -c Release --filter 'FullyQualifiedName~TransactionScopeTests'
```

The reference cases come from the SqlClient 8.0.0 release used by this project.

| Scenario | What the local test checks |
| --- | --- |
| [Automatic and explicit enlistment](https://github.com/dotnet/SqlClient/blob/v8.0.0/src/Microsoft.Data.SqlClient/tests/ManualTests/SQL/TransactionTest/TransactionEnlistmentTest.cs) | A separate connection reads the inserted row after commit, rollback, or an unenlisted write. Each case runs with pooling on and off. A separate test enlists a volatile participant that vetoes prepare and checks both the exception and the rolled-back row. |
| [Isolation across pool reuse](https://github.com/dotnet/SqlClient/blob/v8.0.0/src/Microsoft.Data.SqlClient/tests/ManualTests/SQL/TransactionTest/TransactionScopeIsolationReassertTest.cs) | An asynchronous reopen reuses the same physical connection. The test queries the SQL session for each of four isolation levels before and after reuse. |
| [Aborting with an outstanding reader](https://github.com/dotnet/SqlClient/blob/v8.0.0/src/Microsoft.Data.SqlClient/tests/ManualTests/SQL/TransactionTest/TransactionTest.cs) | After aborting with an unread result, the next query must return its own result. The four cases vary pooling and MARS. |
| [Distributed transaction promotion](https://github.com/dotnet/SqlClient/blob/v8.0.0/src/Microsoft.Data.SqlClient/tests/ManualTests/SQL/TransactionTest/DistributedTransactionTest.cs) | A second simultaneous SQL connection promotes the scope. An independent query checks both rows after commit or rollback. These cases require a Windows client, working MSDTC connectivity to the test server and `SQLCLIENT_XA_MSDTC_TESTS=1`. |

The XA-specific cases give the ambient scope and the XA owner opposite decisions, then read the rows through independent connections. The mixed-database cases suppress the outer scope, run the coordinator against SQL Server and PostgreSQL, then resume the outer scope for an ordinary SQL write. [XA and scope tests](../tests/XASharp.IntegrationTests/TransactionScopeTests.cs)

## Additional live cases

- The four-database nested scope tests have a self-contained Docker fixture. See [running the nested order scenario](#four-database-nested-order-scenario).
- For two SQL Server instances, set `SQLCLIENT_XA_SECOND_TESTS=1` and `SQLCLIENT_XA_SECOND_CONNECTION`. Provision the same dedicated database, table and permissions on the second instance. The test checks the server names and independently recovers each branch of the same global ID.
- The tracked-outcome and rollback reconciliation cases use the outcome tables above. They retain their evidence rows for inspection and run with read-committed snapshot enabled.
- For acknowledgement loss, set `SQLCLIENT_XA_FAULT_TESTS=1`. Use an explicit `tcp:host,port` or `host,port` in the primary SQL connection string. The test opens a loopback listener for one control session and drops the first server reply after arming. It preserves the TLS byte stream during login and setup. The same switch runs the session pool cases, which relay every session through a loopback listener, count logins there and close, refuse or cut sessions to imitate KILL, an unavailable server and a lost reply.
- For the custom table names, install the outcome scripts a second time in the same databases as `XaCustom.Registration` and `XaCustom.BranchMarker` on SQL Server and `XaCustom.Branch_Outcome` on PostgreSQL, grant the same permissions and set `SQLCLIENT_XA_CUSTOM_TABLE_TESTS=1`. Add a column to the PostgreSQL table that records the writer's setting: `writer_synchronous_commit text DEFAULT current_setting('synchronous_commit')`. The HTTP fixture accepts `--custom-tables`.
- The last resource and custom table tests have their own Docker fixture run: `run_nested_scopes.py --last-resource`. It installs both sets of tables.
- For a server restart, set `SQLCLIENT_XA_RESTART_CONTAINER` to the disposable SQL Server container on the local Docker engine. This case **restarts the named container**. Run it from a client with Docker CLI access. It checks that the container hostname matches the SQL machine name, waits for login readiness and verifies that tempdb was recreated before resolving the branch. Run it separately from other processes that use the test database.

```sh
dotnet test tests/XASharp.IntegrationTests -c Release --filter FullyQualifiedName~PreparedBranchSurvivesServerRestart
```

## Four-database nested order scenario

From the repository root, use Python 3, the .NET 10 SDK and a Linux Docker engine. The fixture starts disposable SQL Server Developer and PostgreSQL containers on a private network, builds the test project, runs xUnit from a Linux .NET SDK container and removes the database containers and network. Set `ACCEPT_EULA=Y` to accept the Microsoft SQL Server container license for this run.

```sh
ACCEPT_EULA=Y python3 tests/XASharp.IntegrationTests/fixtures/run_nested_scopes.py
```

| Resource | Database | Application login | Committed order |
| --- | --- | --- | --- |
| SQL Server orders | SqlXaOrdersTest | xa_orders | 3 requested, reserved and shipped |
| PostgreSQL stock | sqlxa_stock_test | xa_stock | 7 available, 0 reserved, 0 packed, 3 shipped |
| SQL Server billing | SqlXaBillingTest | xa_billing | 120 gross, 12 discount, 108 paid |
| PostgreSQL ledger | sqlxa_ledger_test | xa_ledger | 0 receivable, 108 cash, 2 postings |

The test uses six standard .NET `TransactionScope` instances with up to three active at once. Each resource has a configured `DbDataSource`. The ten updates open their connections with `DbConnection.OpenAsync()`. In-branch reads of the updated order also exercise `DbConnection.Open()`. All ten updates share one global ID and each resource reuses its own server session and branch. Writers run at the scope's default serializable isolation. SQL Server has read-committed snapshot enabled so independent observers can check the original values while the writers hold locks. After completion, new sessions check every business column.

The first case completes every scope and commits the order. The second omits the deepest scope's `Complete()` after ten successful updates. The third tries to collect 109 against a receivable of 108 in the tenth statement. It catches the PostgreSQL constraint error and still requests commit. Independent sessions check each successful prepare vote by looking up the exact SQL Server XID or PostgreSQL GID. Four branches prepare on commit, zero on the omitted vote and three before the rejected ledger prepare. Both abort cases must leave all four databases at their original values.

To use an equivalent pre-provisioned fixture, set `SQLCLIENT_XA_TESTS=1`, `SQLCLIENT_XA_NESTED_TESTS=1` and supply the four connection strings through `SQLCLIENT_XA_NESTED_ORDERS`, `SQLCLIENT_XA_NESTED_STOCK`, `SQLCLIENT_XA_NESTED_BILLING` and `SQLCLIENT_XA_NESTED_LEDGER`. Use the table definitions and grants in the fixture. Each writer must have access only to its own application database within its engine pair. [Provisioning script](../tests/XASharp.IntegrationTests/fixtures/run_nested_scopes.py) and [xUnit cases](../tests/XASharp.IntegrationTests/NestedScopeTests.cs).
