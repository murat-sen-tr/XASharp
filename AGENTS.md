# XASharp — agent instructions

Canonical, tool-agnostic context for coding agents (Codex reads this file; Claude Code imports it through `CLAUDE.md`). Edit shared rules here, not in `CLAUDE.md`. Prefer linking to `docs/` over copying it.

## What this is

A .NET 10 proof of concept that coordinates SQL Server (XA) and PostgreSQL (prepared transactions) writes, including writes owned by another HTTP service, from one `TransactionScope` using two-phase commit. The coordinator runs in-process, records one decision in a SQLite journal and resumes delivery after a crash. No MSDTC on the Linux host.

Start with [README.md](README.md), then [docs/PRD.md](docs/PRD.md) (guarantee and acceptance criteria) and [docs/known-limitations.md](docs/known-limitations.md) (operating limits).

## Layout

| Path | Role |
| --- | --- |
| `src/XASharp` | Coordinator, `TransactionJournal` (SQLite), decisions, recovery contracts (`IRecoverableResource`, `PrepareVote`, `Decision`) |
| `src/XASharp.SqlServer.Xa` | Raw SQL Server XA branches over `Microsoft.Data.SqlClient`: XID encoding, cookie propagation, `XaResource`, tracked outcomes |
| `src/XASharp.SqlServer` | Adapts XA branches to the coordinator |
| `src/XASharp.PostgreSql` | PostgreSQL prepared-transaction resource (Npgsql) |
| `src/XASharp.SystemTransactions` | `TransactionScopeAdapter`, scope connections, imported branches |
| `src/XASharp.Http` | ASP.NET Core middleware + `HttpClient` handler for HTTP participants |
| `src/XASharp.Distribution` | Packs everything into the single `XASharp` NuGet package (also ships `sql/*.sql` under `tools/`) |
| `sql/` | Participant/outcome schemas; must stay byte-identical to the packaged copies (CI compares them) |
| `tests/XASharp.Tests`, `tests/XASharp.SqlServer.Xa.Tests` | Offline unit suites |
| `tests/XASharp.IntegrationTests` | Live database/HTTP cases; skipped unless `SQLCLIENT_XA_*` switches are set |
| `tests/PackageSmoke` | Installs the packed package from a local feed and exercises all assemblies |
| `samples/` | Runnable branch, crash-recovery and two-service HTTP examples |

Shared build settings live in `Directory.Build.props` (net10.0, C# 14, nullable, implicit usings, and `XaSqlClientVersion`, shared with tests) and `src/Directory.Build.props` (other pinned dependency versions).

## Commands

Run from the repository root.

```sh
dotnet build XASharp.sln -c Release
dotnet test XASharp.sln -c Release --no-build
```

Pick the smallest relevant check from the table in [CONTRIBUTING.md](CONTRIBUTING.md#choose-the-relevant-tests). Live fixtures need Docker (linux/amd64), Python 3 and SQL Server EULA acceptance:

```sh
ACCEPT_EULA=Y python3 tests/XASharp.IntegrationTests/fixtures/run_nested_scopes.py
ACCEPT_EULA=Y python3 tests/XASharp.IntegrationTests/fixtures/run_nested_scopes.py --http-services
```

Live switches and connection settings: [docs/sqlserver-configuration.md](docs/sqlserver-configuration.md#additional-live-cases).

## Rules that are easy to break

- **Do not bump `Microsoft.Data.SqlClient` casually.** The XA adapter reflects over private members, so `CookiePropagation` accepts only builds listed in its `Verified` table (6.1.6, 6.1.7, 8.0.0). The default build compiles against `[6.1.6]` (the oldest verified build, so the package also loads on newer ones), and the package declares `[6.1.6, 8.0.0]`. Build and test against another verified build with `-p:XaSqlClientVersion=[8.0.0]`. Adding a version needs live XA evidence in [docs/feasibility-report.md](docs/feasibility-report.md#sqlclient-61x).
- **Name the protocol phase** a change touches (start, work, prepare, decision, delivery) and state what is durable before an interruption and what the next process must observe.
- **Keep fixtures isolated.** The SQL Server XA recover scan sees other applications' branches; a recovery test must match the entire XID it created and verify only its own rows. The restart case deliberately restarts its named SQL Server container.
- **`sql/*.sql` changes** ship inside the package; keep them in sync with the code that uses them and the setup docs.
- **Redact** connection strings, passwords, bearer tokens, private hostnames and business payloads in any shared output; journals and DB dumps expose transaction history.
- **Internals** are visible only along these `InternalsVisibleTo` edges (not transitive): `XASharp` → `SystemTransactions`; `SystemTransactions` → `Http`, `Tests`; `SqlServer.Xa` → `SqlServer`, `SqlServer.Xa.Tests`. Keep new cross-assembly access on these edges instead of widening public API.
- **Docs language:** English, except `README.tr.md` and `docs/transactionscope-test-map.md` (Turkish). Update both READMEs when user-facing behavior changes.

## CI and releases

`.github/workflows/nuget.yml` builds, runs both offline suites, packs and smoke-installs on every PR/push to `main`. Publishing to NuGet.org happens only from a published GitHub Release (`v<version>` tag) via Trusted Publishing. Never create tags or releases, or push, without the maintainer asking. Details: [CONTRIBUTING.md](CONTRIBUTING.md#ci-and-nuget-releases).
