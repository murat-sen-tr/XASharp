# Contributing to XASharp

Start with the [product requirements](docs/PRD.md) for the transaction guarantee and the [operating limits](docs/known-limitations.md) for the supported evaluation setup. The solution targets .NET 10. Release builds exercise the same pinned SqlClient binary used by the compatibility tests.

## Choose the relevant tests

Run these commands from the repository root. With live-test switches unset, the integration cases appear as skipped. Package restore needs access to NuGet or a populated local package cache.

```sh
dotnet build XASharp.sln -c Release
dotnet test XASharp.sln -c Release --no-build
```

| Area changed | Smallest relevant check |
| --- | --- |
| Cookie propagation, XID encoding, driver version guard | `dotnet test tests/XASharp.SqlServer.Xa.Tests -c Release`. For changes to the binary contract, exercise a real SQL Server branch and update the [feasibility evidence](docs/feasibility-report.md). |
| Coordinator decision, exclusive ownership, scopes or connection leases | `dotnet test tests/XASharp.Tests -c Release`. For changes to a failure boundary, use the corresponding [crash case](tests/XASharp.IntegrationTests/CoordinatorRecoveryTests.cs). |
| Database enlistment, permissions or participant schema | Use the [dedicated database setup](docs/sqlserver-configuration.md) and run the affected integration cases. Check the business rows using fresh observer connections. |
| HTTP work, vote or phase-two delivery | Run the [two-service fixture](docs/http-participants.md#running-the-sample). Check participant acknowledgements and remaining prepared branches after recovery. |
| Documentation or examples | Follow the affected commands from the repository root. Check relative links, configuration names and expected results against the sample or fixture. |

## Describe a change or report a failure

For a protocol change, identify which phase it affects (start, work, prepare, decision or delivery). State what was durable before the interruption and what the next process should observe. Include the smallest reproduction and the tests actually run. For a database-dependent result, include SDK, provider and server versions, platform, enabled test selection and pass/skip counts.

Use a synthetic marker when sharing output. Redact connection strings, passwords, bearer tokens, private hostnames and business payloads. A journal or database dump can reveal participant identities and transaction history. A redacted transaction timeline is usually enough for a maintainer to reproduce the problem.

Keep fixtures isolated. The SQL Server XA scan can see other applications' branches. A recovery test should match the entire XID it created and verify its own rows. The restart case deliberately restarts its named SQL Server container. [Live-test controls](docs/sqlserver-configuration.md#additional-live-cases)
