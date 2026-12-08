# Contributing to XASharp

Start with the [product requirements](docs/PRD.md) for the transaction guarantee and the [operating limits](docs/known-limitations.md) for the supported evaluation setup. The solution targets .NET 10. Release builds compile against SqlClient 6.1.6, and the package accepts the verified builds 6.1.6, 6.1.7 and 8.0.0. Select another build with `-p:XaSqlClientVersion=[8.0.0]`.

## Choose the relevant tests

Run these commands from the repository root. With live-test switches unset, the integration cases appear as skipped. Package restore needs access to NuGet or a populated local package cache.

```sh
dotnet build XASharp.sln -c Release
dotnet test XASharp.sln -c Release --no-build
```

| Area changed | Smallest relevant check |
| --- | --- |
| Cookie propagation, XID encoding, driver version guard | `dotnet test tests/XASharp.SqlServer.Xa.Tests -c Release`, repeated with `-p:XaSqlClientVersion=[6.1.7]` and `[8.0.0]`. For changes to the binary contract or a new SqlClient version, exercise a real SQL Server branch and update the [feasibility evidence](docs/feasibility-report.md). |
| Coordinator decision, exclusive ownership, scopes or connection leases | `dotnet test tests/XASharp.Tests -c Release`. For changes to a failure boundary, use the corresponding [crash case](tests/XASharp.IntegrationTests/CoordinatorRecoveryTests.cs). |
| Database enlistment, permissions or participant schema | Use the [dedicated database setup](docs/sqlserver-configuration.md) and run the affected integration cases. Check the business rows using fresh observer connections. |
| HTTP work, vote or phase-two delivery | Run the [two-service fixture](docs/http-participants.md#running-the-sample). Check participant acknowledgements and remaining prepared branches after recovery. |
| Documentation or examples | Follow the affected commands from the repository root. Check relative links, configuration names and expected results against the sample or fixture. |

## Describe a change or report a failure

For a protocol change, identify which phase it affects (start, work, prepare, decision or delivery). State what was durable before the interruption and what the next process should observe. Include the smallest reproduction and the tests actually run. For a database-dependent result, include SDK, provider and server versions, platform, enabled test selection and pass/skip counts.

Use a synthetic marker when sharing output. Redact connection strings, passwords, bearer tokens, private hostnames and business payloads. A journal or database dump can reveal participant identities and transaction history. A redacted transaction timeline is usually enough for a maintainer to reproduce the problem.

Keep fixtures isolated. The SQL Server XA scan can see other applications' branches. A recovery test should match the entire XID it created and verify its own rows. The restart case deliberately restarts its named SQL Server container. [Live-test controls](docs/sqlserver-configuration.md#additional-live-cases)

## CI and NuGet releases

Pull requests and pushes to `main` run the Release build, both offline test suites and a package installation test on Linux with .NET 10. A separate console project installs the single `XASharp` package from the freshly packed local feed and exercises APIs from its six assemblies. It commits and reopens a SQLite journal. The workflow attaches the tested package to the run. To include the SQL Server Developer and PostgreSQL Docker fixtures, set the repository variable `XASHARP_ACCEPT_SQLSERVER_EULA=Y` after accepting Microsoft's container license terms.

**Rehearse a version.** In **Actions → CI and NuGet → Run workflow**, select the intended ref and enter a version such as `0.1.0-preview.2`. Inspect `XASharp.<version>.nupkg` in the run artifact. A manual rehearsal ends after verification.

**Configure the publisher.** On NuGet.org, create a GitHub Trusted Publishing policy for owner `murat-sen-tr`, repository `XASharp`, workflow filename `nuget.yml` and environment `nuget`. Scope the policy to the `XASharp` package ID. In GitHub, set the Actions variable `NUGET_USER` to that NuGet.org account’s profile name. The publish job requests a short-lived credential with GitHub OIDC. [NuGet Trusted Publishing](https://learn.microsoft.com/en-us/nuget/nuget-org/trusted-publishing)

**Publish.** Create a GitHub Release from the tested commit using a tag such as `v0.1.0-preview.2`. Mark preview versions as prereleases. Publishing the release runs verification for that tag, then uploads the verified `XASharp` package to NuGet.org with the version from the tag. A push to a branch or creation of a tag alone runs no publication step.

**Retry a failed publication.** Correct the reported error, then use **Re-run failed jobs** on the original release run. The publishing job downloads the verified artifact and skips versions already accepted by NuGet.org. Once a version has been uploaded, use a new version and tag for any changed contents.
