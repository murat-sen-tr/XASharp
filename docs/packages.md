# XASharp for .NET

Use one `XASharp` package to coordinate SQL Server and PostgreSQL writes in a .NET 10 `TransactionScope`. Install the same package in the calling service and the participating service when a transaction crosses HTTP.

```sh
dotnet add package XASharp --version 0.1.0-preview.4
```

The package includes the coordinator, SQLite decision journal, both database adapters, the low-level SQL Server XA API and the HTTP client and middleware. NuGet resolves the database drivers. The SQL Server adapter accepts `Microsoft.Data.SqlClient` 6.1.6 (the default), 6.1.7 and 8.0.0; reference one of the latter directly to use it, and any other build is rejected before a connection opens. Framework-dependent deployments need the ASP.NET Core 10 runtime. SQL Server uses its server-side DTC component for XA. This preview is intended for evaluation.

## Configure your application

| Where the writes happen | What to configure |
| --- | --- |
| One application opens both databases | Register `SqlServerResource` and `PostgresResource` with one coordinator. Use the adapter’s data sources inside the same scope. [Connection setup](https://github.com/murat-sen-tr/XASharp/blob/main/docs/getting-started.md#connect-the-two-databases) |
| The orders service writes SQL Server and calls a ledger service that writes PostgreSQL | Register an enlisted HTTP client in orders. Register `PostgresHttpParticipant` and the participant middleware in ledger. [Two-service example](https://github.com/murat-sen-tr/XASharp/blob/main/docs/http-participants.md) |
| An application manages SQL Server XA branches directly | Use `XaResource` from the `XASharp.SqlServer.Xa` namespace. [Runnable branch example](https://github.com/murat-sen-tr/XASharp/blob/main/samples/XASharp.Samples.BasicXaTransaction/Program.cs) |

Provision the appropriate participant tables before opening the first branch. The package includes the SQL scripts under `tools/sql/`. [Database setup](https://github.com/murat-sen-tr/XASharp/blob/main/docs/sqlserver-configuration.md) · [Recovery walkthrough](https://github.com/murat-sen-tr/XASharp/blob/main/docs/recovery-walkthrough.md) · [Operating limits](https://github.com/murat-sen-tr/XASharp/blob/main/docs/known-limitations.md)

## Upgrading from 0.1.0-preview.4

Existing code works unchanged. The coordinator adds a completion column to an existing journal when it opens it; preview.4 can still open the file.

- `TransactionCoordinator.PurgeCompleted(retention, maxTransactions)` deletes complete transactions from the targets and the journal. Grant DELETE on the outcome tables before calling it. Transactions with HTTP participants are retained. [Purging](https://github.com/murat-sen-tr/XASharp/blob/main/docs/transaction-coordinator.md#purge-finished-transactions)
- Custom resources can implement `IForgettableResource` to take part.
- SQL Server branches log in less often. Control and outcome-observer sessions are reused from pools of their own, so a tracked branch opens one new session instead of four; each SQL Server login can cost about 200 ms. Data sessions are still new for every branch. Idle pooled sessions stay open until SqlClient's idle cleanup closes them and appear under your application name with ` [XASharp control]` or ` [XASharp observer]` appended. [Sessions and connections](https://github.com/murat-sen-tr/XASharp/blob/main/docs/sqlserver-configuration.md#sessions-and-connections)

## Upgrading from 0.1.0-preview.3

Existing code and outcome tables work unchanged. The coordinator adds one column to an existing journal when it opens it. Do not go back to an earlier version while work is pending.

- An open local transaction can decide the outcome as the last resource, so work on one database needs no prepare. [Usage](https://github.com/murat-sen-tr/XASharp/blob/main/docs/transaction-coordinator.md#let-an-open-local-transaction-decide)
- `TransactionCoordinator.Begin` accepts your own transaction ID and an isolation level.
- An HTTP participant's own name can no longer end in three table names, as in `ledger;a.b,c.d,e.f`. That form now identifies custom tables. Other names are unchanged.
- The outcome tables can have other names. [Setup](https://github.com/murat-sen-tr/XASharp/blob/main/docs/sqlserver-configuration.md#other-table-names)

## Upgrading from 0.1.0-preview.2

The package now depends on `Microsoft.Data.SqlClient` `[6.1.6, 8.0.0]` instead of exactly 8.0.0, so applications on the EF Core 10 / SqlClient 6.1 line can use it. Without a direct reference, NuGet now installs SqlClient 6.1.6. To stay on 8.0.0, add `Microsoft.Data.SqlClient` 8.0.0 to the project. The adapter accepts 6.1.6, 6.1.7 and 8.0.0. Any other build fails with `NotSupportedException` before a connection opens.

## Upgrading from 0.1.0-preview.1

Replace direct references to the preview.1 `XASharp.*` packages with one reference to `XASharp` at version `0.1.0-preview.4`. If the project already references `XASharp`, update that entry. The assembly names and namespaces are the same.
