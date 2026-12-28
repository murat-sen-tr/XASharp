# XASharp

[Türkçe](README.tr.md)

Coordinate SQL Server and PostgreSQL writes on Linux from one .NET `TransactionScope` using two-phase commit (2PC), including writes owned by another HTTP service. For example, an orders service can write to SQL Server and call a ledger service that writes to PostgreSQL. XASharp runs the coordinator in the application process, so the Linux application host needs no MSDTC service. The coordinator obtains a prepare vote from each writable participant, records one decision in SQLite, then delivers it. After a crash, it resumes delivery from the original journal.

## Install XASharp

Install **XASharp** in each .NET 10 application or service that participates. The package includes the coordinator, SQL Server XA, PostgreSQL, `TransactionScope` and HTTP support.

```sh
dotnet add package XASharp --version 0.1.0-preview.4
```

For an upgrade from preview.1, replace any individual `XASharp.*` package references with this one. From preview.2, note that NuGet now installs SqlClient 6.1.6 by default; reference SqlClient 8.0.0 directly to keep it. Your existing `using` directives still work. Framework-dependent deployments need the ASP.NET Core 10 runtime. [Database setup and first transaction](docs/getting-started.md) · [NuGet package](https://www.nuget.org/packages/XASharp)

## How writes join the transaction

| Topology | How a write joins the transaction |
| --- | --- |
| One application, separate database servers | Open a connection from the adapter's data source for each server inside the same scope. SQL Server participates through XA. PostgreSQL participates through prepared transactions. [Four-database example](docs/sqlserver-configuration.md#four-database-nested-order-scenario) |
| Separate orders and ledger services | Service A owns the scope and calls B using a configured `HttpClient`. B imports the branch into its request and opens its own PostgreSQL connection. Only A owns the .NET ambient transaction. [Two-service example](docs/http-participants.md) |

**Status** — Proof of concept for .NET 10. The SQL Server adapter depends on private members of verified `Microsoft.Data.SqlClient` builds (6.1.6, 6.1.7 and 8.0.0). The package installs 6.1.6 by default; reference SqlClient 6.1.7 or 8.0.0 directly to use those. Other builds are rejected before a connection opens. The SQL Server instance uses its own DTC component to handle XA branches. The recorded experiments cover specific Linux configurations. [SQL Server configuration](docs/sqlserver-configuration.md#sql-server) · [Compatibility and limits](docs/known-limitations.md) · [Recorded experiments](docs/feasibility-report.md)

## Try it from source

From the repository root, with the .NET 10 SDK installed and NuGet packages available, run

```sh
dotnet build XASharp.sln -c Release
dotnet test XASharp.sln -c Release --no-build
```

With the live-test switches unset, the unit suites exercise the driver contract, scope behavior and journal recovery. The integration project reports skips. To see a real commit and two rollback cases across four databases, the Linux Docker fixture provisions the databases, runs the assertions and removes its containers. It needs Python 3, the SDK, Docker with Linux amd64 container support, and acceptance of the SQL Server Developer container terms.

```sh
ACCEPT_EULA=Y python3 tests/XASharp.IntegrationTests/fixtures/run_nested_scopes.py
```

The commit case ships three units and posts 108 to the ledger. In the two rollback cases, independent readers see the original values in all four databases. [Fixture setup and expected rows](docs/sqlserver-configuration.md#four-database-nested-order-scenario)

### Verify recovery as a new contributor

For a self-contained recovery demonstration, run the fixture in HTTP mode. It starts two service processes and injects a crash while a prepared vote is in flight. It restarts the services, reopens the original journal, and checks the global decision, both database rows and the absence of a remaining prepared branch. Expect all seven HTTP cases to pass, including the two recovery cases. [Expected results for the HTTP fixture](docs/feasibility-report.md#multiple-http-calls-on-one-postgresql-branch)

```sh
ACCEPT_EULA=Y python3 tests/XASharp.IntegrationTests/fixtures/run_nested_scopes.py --http-services
```

To inspect a crash yourself, follow the [two-process recovery walkthrough](docs/recovery-walkthrough.md). It includes the exact writer and recovery commands and one verification query per database. Stop before the global decision and the expected row counts are **0 / 0**. Stop after the commit decision and the expected counts after recovery are **1 / 1**.

## Choose an entry point

| If you need to… | Start here |
| --- | --- |
| Execute commands on one XA-enlisted SQL Server connection | Use `XaResource.Start`, finish the commands, then end and resolve the exact XID. [Runnable branch example](samples/XASharp.Samples.BasicXaTransaction/Program.cs) · [Branch lifecycle](docs/architecture.md) |
| Coordinate SQL Server and PostgreSQL in one process | Configure a `TransactionScopeAdapter` for standard scopes, or use `TransactionCoordinator.Begin` for explicit ownership. [Coordinator APIs and examples](docs/transaction-coordinator.md) |
| Include a PostgreSQL write owned by another service | Register an enlisted `HttpClient` on the caller and a participant data source in the receiving service. [HTTP integration and sample](docs/http-participants.md) |
| Keep a local transaction and add a second database only when needed | Enlist it as the last resource with `EnlistLast`. Its own commit decides for every participant. [Last resource](docs/transaction-coordinator.md#let-an-open-local-transaction-decide) |
| Keep the journal and outcome tables from growing | Call `PurgeCompleted(retention)` periodically. It deletes only complete transactions older than the retention period. [Purging](docs/transaction-coordinator.md#purge-finished-transactions) |
| Find out what happened after a lost reply | Query the coordinator by global ID. For a directly managed SQL Server branch, retain the XID and opt into `StartTracked`. [Recovery walkthrough](docs/recovery-walkthrough.md) · [SQL Server outcome evidence](docs/recovery-protocol.md) |

### What application code looks like

Given two data sources created with `adapter.CreateDataSource("orders")` and `adapter.CreateDataSource("ledger")`, each open joins the ambient scope. The write methods below represent the application's own parameterized commands.

```csharp
using System.Transactions;

using (var scope = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
{
    await using (var order = orders.CreateConnection())
    {
        await order.OpenAsync();
        await WriteOrderAsync(order);
    }

    await using (var entry = ledger.CreateConnection())
    {
        await entry.OpenAsync();
        await WriteLedgerEntryAsync(entry);
    }

    scope.Complete();
}
```

Close readers and release both logical connections before the root scope ends. Root disposal drives the decision. If a commit reply is lost, a durable commit can coexist with an outstanding participant acknowledgement. Keep the global ID from `adapter.CurrentTransactionId` after the first open and before completion so recovery can report when every participant has acknowledged. [Scope and recovery semantics](docs/transaction-coordinator.md#systemtransactions-evaluation)

## Documentation

| Question | Guide |
| --- | --- |
| What problem does the project solve, and how is success measured? | [Product requirements and acceptance criteria](docs/PRD.md) |
| What do I reference in my own .NET project? | [NuGet installation and source checkout](docs/getting-started.md) |
| Which servers, tables and permissions do I need? | [Database setup and opt-in tests](docs/sqlserver-configuration.md) |
| How do branch enlistment and two-phase commit work? | [SQL Server branch lifecycle](docs/architecture.md) · [Two-phase commit across services](docs/architecture.md#two-phase-commit-across-services) |
| How do I verify a decision after a process crash? | [Reproduce and inspect recovery](docs/recovery-walkthrough.md) |
| What has been tested, and under which conditions? | [Feasibility report](docs/feasibility-report.md) · [TransactionScope test mapping (Türkçe)](docs/transactionscope-test-map.md) |
| Where should I start a contribution? | [Contributing and choosing tests](CONTRIBUTING.md) |

## License

XASharp is licensed under the [Apache License, Version 2.0](LICENSE).
