# Product requirements for XASharp

**Status** — Draft for maintainer review. The implementation baseline is the .NET 10 source in this repository. The first-release targets below are proposed acceptance gates. Historical executions, including the configuration used for each run, are recorded in the [feasibility report](feasibility-report.md).

## 1. Executive Summary

**Problem statement.** A .NET application can commit an order on one server before a ledger write fails on another, whether it opens both databases itself or calls a separate service. The application needs one recoverable decision across those writes so that a lost reply does not lead to duplicate charges.

**Proposed solution.** Use a standard .NET `TransactionScope` to coordinate distributed transactions across servers and services through two-phase commit (2PC). XASharp coordinates the transaction inside the .NET application on Linux without a client-side MSDTC service. SQL Server uses its server-side DTC component for XA, PostgreSQL uses prepared transactions, and a remote service imports a branch over authenticated HTTP. The coordinator records the participant roster and global decision and resumes delivery after restart.

**First-release success.** A new contributor can run the example from the README, interrupt a transaction and verify its recovered outcome in both databases using only the published instructions. K1 is the acceptance test for that experience.

| ID | Proposed gate | Measurement |
| --- | --- | --- |
| K1 | One new contributor independently reproduces recovery on both sides of the durable decision boundary. | Run the [two crash checkpoints](recovery-walkthrough.md) with distinct markers. After recovery, require zero matching business rows on each database for a pre-decision crash and exactly one on each for a post-commit-decision crash. Both runs must have all participants acknowledged and zero pending entries on the next pass. |
| K2 | A contributor can build the Release solution and run both unit suites with zero failed tests and zero skipped unit cases. | Follow the [README](../README.md#try-it-from-source) with .NET 10, no database credentials and live-test switches unset. Record integration skips separately. |
| K3 | All three four-database scenarios produce the expected outcome on every database. | Run the [nested-scope fixture](sqlserver-configuration.md#four-database-nested-order-scenario). Verify ten updates on commit and unchanged business values for each rollback case. |
| K4 | All seven selected two-service scenarios run and pass. | Run the [HTTP fixture](http-participants.md#running-the-sample). Require the expected independent database reads and zero remaining prepared branches after cleanup. |

## 2. User Experience & Functionality

The first release is for .NET developers on Linux who need SQL Server and PostgreSQL writes to complete under one `TransactionScope`. A service owner can use the same decision across independently deployed services. A database integration engineer needs direct XA control. An operator needs to determine what happened after a failure.

### US1 · Commit one business operation across databases

As a service developer, I want my SQL Server and PostgreSQL writes to share one `TransactionScope` so that a failed ledger write can roll back the order.

- Opening a connection from an adapter-created data source enlists the resource. Nested `Required` scopes share one global ID across asynchronous calls.
- Completing all scopes produces the expected business values on both engines. Omitting an inner vote leaves the original values and root disposal reports an abort.
- A rejected final database write must prevent a global commit even when earlier writes succeeded and the application requested completion. [Acceptance test](../tests/XASharp.IntegrationTests/NestedScopeTests.cs)

### US2 · Manage one SQL Server branch

As an integration engineer, I want to run SQL on an XA-enlisted connection so that an application I own can prepare and resolve a specific branch.

- The caller receives an open, enlisted data connection. A fresh control connection can find the full prepared XID and deliver the recorded decision.
- Read-only votes finish the branch. For tracked writes, an independent observer can use retained registration and marker evidence to distinguish committed, rolled back and unknown outcomes. [Branch tests](../tests/XASharp.IntegrationTests/BranchTests.cs) · [Tracked outcomes](recovery-protocol.md#querying-a-completed-sql-server-branch)

### US3 · Recover without repeating business writes

As an operator, I want to resume the original transaction after the coordinator dies so that an interrupted reply does not duplicate a payment.

- Opening the original journal under exclusive ownership exposes the participant roster. An abandoned transaction without a decision receives rollback. A durable commit survives a lost reply.
- Status exposes the global decision, each participant acknowledgement and overall completion. A second recovery pass skips a fully acknowledged transaction.
- Recovery with a missing journal or a changed participant identity cannot report a successful delivery based on the replacement. [Decision rules and storage assumptions](transaction-coordinator.md#decisions-and-recovery) · [Recovery tests](../tests/XASharp.IntegrationTests/CoordinatorRecoveryTests.cs)

### US4 · Join a remote service's database writes

As a service owner, I want to record and collect a receivable through the ledger service so that each service keeps its own database credentials and both share the order decision.

- Two ordered business calls in the same scope use the same PostgreSQL branch. The second call sees the first write, while an independent session sees neither before commit.
- A business acknowledgement identifies the branch and operation sequence. Preparing requires a separate vote through the last acknowledged sequence. A lost vote or rejected second write prevents commit.
- A prepared participant survives service restart. The owner can finish delivery using the original journal, branch identity and stable endpoint. [HTTP contract](http-participants.md#http-contract-and-recovery) · [Two-service acceptance tests](../tests/XASharp.IntegrationTests/HttpServiceTests.cs)

**User flow.** Provision the resource managers and outcome tables → register stable resource names and the journal → open application connections inside the scope → execute and close them → complete and dispose the scope → inspect the decision and recover outstanding acknowledgements if needed.

**Non-goals for the first release.** Automatic enlistment of arbitrary provider connections, external transaction-manager promotion, multi-host journal failover, atomicity for email or other non-transactional side effects, and a throughput or latency SLA. The prototype assumes a single journal owner and continued access to the original writable databases. [Operating limits](known-limitations.md)

## 3. AI System Requirements (If Applicable)

The product has no AI component. Its correctness checks compare journal decisions, database rows, branch identifiers and protocol replies.

## 4. Technical Specifications

### Architecture and data flow

```mermaid
flowchart LR
    App[".NET application"] --> Scope["TransactionScope adapter"]
    App -->|explicit API| Core["Transaction coordinator"]
    Scope --> Core
    Core -->|roster, decision, acknowledgements| Journal[("Local SQLite journal")]
    Core --> Sql["SQL Server adapter"]
    Sql -->|control and data connections| XA[("SQL Server XA")]
    Core --> Pg["PostgreSQL adapter"]
    Pg --> Prepared[("PostgreSQL prepared transactions")]
    Core --> Http["HTTP resource"]
    Http -->|work, vote, decision| Service["Ledger service"]
    Service --> Prepared
```

The coordinator journals enlistment before work starts. A writable branch must vote prepared before the owner records commit. A read-only vote releases the branch from phase two. After the decision is durable, the owner delivers it to outstanding participants and records each acknowledgement. During this interval, committed data can already be visible on one database while another is still prepared. [Implementation and state model](../src/XASharp/Transactions.cs) · [Decision protocol](transaction-coordinator.md#decisions-and-recovery)

The application that owns the scope can open both data sources itself, or the ledger service can own the PostgreSQL connection. Only the initiating process has the original .NET ambient transaction. Its enlisted HTTP client sends the branch identity to the receiver. A successful business response acknowledges a numbered operation. The coordinator requests a separate prepare vote when the root scope completes. [Ordered HTTP protocol](http-participants.md#http-contract-and-recovery)

### Integration points

| Boundary | Contract |
| --- | --- |
| .NET application | `TransactionScopeAdapter.CreateDataSource` for ambient scopes or `TransactionCoordinator.Begin` for explicit ownership. The scope adapter accepts `Serializable` and `ReadCommitted`. |
| SQL Server | SqlClient 6.1.6, 6.1.7 and 8.0.0 (compiled against 6.1.6), server XA procedures and a separate data session. The driver guard validates the private cookie propagation members before opening a resource. Tracked outcomes require registration and commit-marker tables. |
| PostgreSQL | Npgsql, a prepared-transaction capacity sized for the workload, and an outcome table. Recovery uses the same writable database and a role able to resolve the branch. |
| HTTP participant | A configured JSON POST route for business work and authenticated endpoints for vote, commit and rollback. The enlisted client sequences requests to the same remote branch. |
| Storage | A persistent local filesystem holds the journal and its ownership file. Stable resource names and endpoint identities associate a journal entry with its original participant. |

[Project references](getting-started.md#select-project-references) · [Database configuration](sqlserver-configuration.md) · [HTTP provisioning](http-participants.md#integrating-service-b)

### Security and privacy

Use separate database identities with the permissions listed for each participant. The SQL Server adapter needs access to the XA procedures in `master` and its own business database. The HTTP participant authenticates with a bearer credential, supports HTTPS between hosts and permits loopback HTTP for local tests. Database connection strings and bearer credentials belong in runtime configuration.

Restrict access to the journal, outcome tables and HTTP protocol tables. They contain branch identifiers and recovery evidence. The compatible single-request HTTP path can also persist a business response. Editing or removing evidence can invalidate later reconciliation. Retention, backup and access policies for a production deployment require a separate decision. [HTTP contract](http-participants.md) · [Retention and recovery](recovery-protocol.md)

## 5. Risks & Roadmap

The phase names below are planning labels. Release dates, staffing and budget remain open.

| Phase | Deliverable | Exit condition |
| --- | --- | --- |
| MVP · public evaluation | Source checkout, branch API, coordinated scopes, HTTP sample and recovery walkthrough | A maintainer records a new contributor’s K1 run, the K2–K4 test results and the distribution license. |
| v1.1 · proposed repeatability work | Repeatable release verification on a declared platform and database matrix | Each claimed configuration has a recorded build, selected live cases, skip counts and cleanup evidence. A second contributor reproduces recovery on another declared configuration. |
| v2.0 · proposed production evaluation | An operating envelope for a selected workload and failure model | Owners agree load, recovery-time and retention targets, measure them and document restore and failover evidence before expanding support claims. |

| Risk | Consequence | Verification or mitigation |
| --- | --- | --- |
| SqlClient changes private members or trimming removes them | Branch association can fail at startup | Keep the verified-version guard and binary-contract tests. Revalidate on real servers before accepting a new provider build. |
| A prepared database or its owner is unavailable | Locks can persist and visibility can differ during delivery | Monitor incomplete acknowledgements, preserve the journal and repeat recovery when the participant returns. |
| A restore loses the journal or replaces a participant | Surviving databases may disagree with the available decision evidence | Keep the journal and original participant state as a recovery set. Treat storage-loss recovery and cross-host failover as unverified. |
| A remote process restarts between business calls | Unprepared work on its live PostgreSQL session is lost | Route ordered work to its owning process. Reject continuation after restart, roll back and use the original IDs to finish delivery. |
| Backup, retained records or large prepared sets outgrow tested limits | Journal growth or a bounded XA scan can stop recovery | Measure journal size and prepare backlog under the intended workload. The SQL Server scan fails on a full 8,000-byte result. Validate retention and capacity before setting an operating limit. |

[Known limitations](known-limitations.md) · [Recorded evidence and outstanding experiments](feasibility-report.md)
