# Getting started with XASharp

[README](../README.md) · [Database provisioning](sqlserver-configuration.md)

## Install from NuGet

Run the following command in each participating .NET 10 application. This one package includes the SQL Server, PostgreSQL, `TransactionScope` and HTTP APIs.

```sh
dotnet add package XASharp --version 0.1.0-preview.3
```

Continue with [connecting the two databases](#connect-the-two-databases) or the [two-service HTTP setup](http-participants.md). For an existing preview.1 project, replace the individual package references. [Upgrade instructions](packages.md#upgrading-from-010-preview1)

## Build from a source checkout

Use the .NET 10 SDK. The solution includes the libraries, three samples and three xUnit projects. The following commands assume the current directory contains `XASharp.sln`. The first build restores the dependencies. When you reference the branch library, use one of the verified SqlClient builds (6.1.6, 6.1.7 and 8.0.0).

## Select project references

Each runtime library under `src/` uses the same name for its directory, project, assembly and public namespace. `XASharp` contains the coordinator and journal. In a `TransactionScope`, both database adapters expose the same logical `ScopeConnection` to application code.

| Database adapter | Physical connection | How the adapter prepares the branch |
| --- | --- | --- |
| `XASharp.SqlServer.SqlServerResource` | `Microsoft.Data.SqlClient.SqlConnection` | Calls the SQL Server XA procedures through `XASharp.SqlServer.Xa`. Applications can also reference this library to manage an XA branch directly. |
| `XASharp.PostgreSql.PostgresResource` | `Npgsql.NpgsqlConnection` | Executes PostgreSQL’s `PREPARE TRANSACTION` and verifies the branch ID in `pg_prepared_xacts`. |

The following POSIX shell commands create a temporary console project with both database adapters and the `TransactionScope` integration.

```sh
repo="$(pwd -P)"
workdir="$(mktemp -d)"
demo="$(cd "$workdir" && pwd -P)/XaDemo"
dotnet new console --name XaDemo --output "$demo" --framework net10.0
dotnet add "$demo/XaDemo.csproj" reference \
  "$repo/src/XASharp.SqlServer/XASharp.SqlServer.csproj" \
  "$repo/src/XASharp.PostgreSql/XASharp.PostgreSql.csproj" \
  "$repo/src/XASharp.SystemTransactions/XASharp.SystemTransactions.csproj"
dotnet build "$demo/XaDemo.csproj"
```

| API used by the application | Project |
| --- | --- |
| SQL Server XA operations and tracked branch outcomes | [XASharp.SqlServer.Xa](../src/XASharp.SqlServer.Xa/XASharp.SqlServer.Xa.csproj) |
| Journal, explicit transactions, status and recovery | [XASharp](../src/XASharp/XASharp.csproj), also referenced transitively by the adapters |
| SQL Server and PostgreSQL participants | [SQL Server](../src/XASharp.SqlServer/XASharp.SqlServer.csproj) and [PostgreSQL](../src/XASharp.PostgreSql/XASharp.PostgreSql.csproj) |
| Standard .NET scopes and per-resource data sources | [XASharp.SystemTransactions](../src/XASharp.SystemTransactions/XASharp.SystemTransactions.csproj) |
| ASP.NET Core participant middleware and enlisted HTTP client | [XASharp.Http](../src/XASharp.Http/XASharp.Http.csproj) |

## Connect the two databases

1. Provision SQL Server XA and PostgreSQL prepared transactions. Install the branch outcome tables in the writable business databases and grant the participant accounts the documented permissions. [Setup and SQL scripts](sqlserver-configuration.md)
2. Choose a stable resource name per database and a persistent local journal path. Configure the credentials outside the source tree. Only the first installation should create the journal. On restart, open the original journal and run recovery. [Ownership and restart](transaction-coordinator.md#storage-and-ownership-limits)
3. Create one adapter and a data source per resource. Use the same data sources throughout the application. The following setup assumes configuration supplies the two connection strings, journal path and first-installation flag.

```csharp
using XASharp;
using XASharp.PostgreSql;
using XASharp.SqlServer;
using XASharp.SystemTransactions;

using var coordinator = new TransactionCoordinator(journalPath, [
    new SqlServerResource("orders", sqlConnectionString),
    new PostgresResource("ledger", pgConnectionString)
], createJournalIfMissing: firstInstallation);

var adapter = new TransactionScopeAdapter(coordinator, TimeSpan.FromSeconds(45));
using var orders = adapter.CreateDataSource("orders");
using var ledger = adapter.CreateDataSource("ledger");
```

Open each logical connection inside the scope and await its commands. Dispose the command, reader and connection before completing the scope. The default isolation is `Serializable`. The adapter also accepts `ReadCommitted`. The runnable four-database example uses EF Core and Dapper with exactly this ownership model. [Scope example](../README.md#what-application-code-looks-like) · [Four-database test](../tests/XASharp.IntegrationTests/NestedScopeTests.cs)

## Run a standalone example

| Example | Configuration | Observable result |
| --- | --- | --- |
| [XASharp.Samples.BasicXaTransaction](../samples/XASharp.Samples.BasicXaTransaction/Program.cs) | Set `SQLCLIENT_XA_TEST_CONNECTION` for the dedicated `SqlClientXaTest` database and install the probe table. Run `dotnet run --project samples/XASharp.Samples.BasicXaTransaction -c Release`. | The program prints the generated XID, prepares it, finds it in recovery and commits. The probe row remains for inspection. |
| [XASharp.Samples.CrashRecovery](../samples/XASharp.Samples.CrashRecovery/Program.cs) | Configure both dedicated test databases and a persistent journal. [Commands and verification queries](recovery-walkthrough.md) | A second process finishes the original decision. Independent connections can verify the marker in each database. |
| [XASharp.Samples.HttpOrderServices](../samples/XASharp.Samples.HttpOrderServices/Program.cs) | Use the Docker fixture or start the orders and ledger roles with their own credentials. [Service configuration](http-participants.md#running-the-sample) | One order submission drives SQL Server and PostgreSQL writes. The orders service exposes the global decision and acknowledgements by transaction ID. |
