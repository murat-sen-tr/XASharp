# XASharp for .NET

XASharp coordinates SQL Server and PostgreSQL writes across databases and HTTP services with two-phase commit. The .NET 10 application owns the decision journal. SQL Server uses its server-side DTC component for XA. This release is intended for evaluation.

| Package | Use it for |
| --- | --- |
| `XASharp` | The transaction coordinator, SQLite journal and recovery API |
| `XASharp.SqlServer.Xa` | Direct control over a SQL Server XA branch using the pinned Microsoft.Data.SqlClient binary |
| `XASharp.SqlServer` | Registering SQL Server with the coordinator |
| `XASharp.PostgreSql` | Registering PostgreSQL prepared transactions through Npgsql |
| `XASharp.SystemTransactions` | Opening participant connections inside a .NET TransactionScope |
| `XASharp.Http` | Enlisting a remote PostgreSQL participant over HTTP |

For a .NET service using standard scopes with both database engines, install the following packages in the application project. Use the same version for all three.

```sh
dotnet add package XASharp.SqlServer --version 0.1.0-preview.1
dotnet add package XASharp.PostgreSql --version 0.1.0-preview.1
dotnet add package XASharp.SystemTransactions --version 0.1.0-preview.1
```

Provision the participant tables before opening the first branch. The SQL Server XA, PostgreSQL and HTTP packages include their schema scripts under `tools/sql/` inside the package. The application or operator runs these scripts in the appropriate database.

[Getting started](https://github.com/murat-sen-tr/XASharp/blob/main/docs/getting-started.md) · [Database setup](https://github.com/murat-sen-tr/XASharp/blob/main/docs/sqlserver-configuration.md) · [Recovery walkthrough](https://github.com/murat-sen-tr/XASharp/blob/main/docs/recovery-walkthrough.md) · [Operating limits](https://github.com/murat-sen-tr/XASharp/blob/main/docs/known-limitations.md)
