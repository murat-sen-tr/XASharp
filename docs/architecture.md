# Branch lifecycle

```mermaid
sequenceDiagram
    participant App as Application
    participant C as Control SqlConnection
    participant D as Data SqlConnection
    participant RM as SQL Server XA and DTC
    App->>C: Start with XID
    C->>RM: xp_sqljdbc_xa_start
    RM-->>C: Status and binary cookie
    App->>D: PropagateTransactionCookie(cookie)
    D->>RM: TDS transaction manager request 1
    RM-->>D: Enlistment and transaction descriptor
    App->>D: Execute SQL
    App->>C: End
    C->>RM: xp_sqljdbc_xa_end
    D->>RM: Propagate empty payload and disconnect
    C->>RM: xp_sqljdbc_xa_prepare
    RM-->>C: Prepared or read-only vote
    opt Prepared, caller decided to commit
        C->>RM: xp_sqljdbc_xa_commit
    end
```

One `XaResource` owns one control session and at most one active data session. Both target the same instance. The control connection opens master so it can resolve branches even if the application database is still recovering. The data session opens the application database. The data connection is opened before Start, and the caller receives it only after the cookie is propagated and `XACT_STATE()` returns 1. End calls the server procedure first, delists the data session and closes it. A control session can start another branch afterward. A new control session on the same resource manager can resolve a prepared XID.

A caller may choose one-phase commit immediately after a successful End when the branch is the sole participant. A two-phase caller inspects the prepare vote. A read-only vote completes the branch. Rollback accepts the exact branch XID. Forget acknowledges a heuristic outcome after reconciliation.

The SQL Server branch library depends on SqlClient. It uses the provider's TDS transport on the client. EF Core and Dapper call the ordinary open connection.

The optional coordinator references SQLite for its decision journal and defines a provider-independent resource interface. Separate adapters depend on the coordinator interfaces and on XASharp.SqlServer.Xa or Npgsql respectively. A transaction keeps one open branch per registered resource and one lease at a time per branch. The recovery service opens independent connections to deliver the journaled decision after a crash. [Coordinator architecture and usage](transaction-coordinator.md).

## Two-phase commit across services

In the [orders and ledger example](../samples/XASharp.Samples.HttpOrderServices/Program.cs), service A owns the .NET scope, SQL Server connection and coordinator journal. Service B owns the PostgreSQL connection. The HTTP participant protocol lets A count B as one participant even when the application calls B twice. B's business replies acknowledge work on a live branch. Its later prepare reply votes on the entire sequence.

```mermaid
sequenceDiagram
    participant A as Orders service and coordinator
    participant J as SQLite journal
    participant S as SQL Server XA
    participant B as Ledger service
    participant P as PostgreSQL
    A->>J: Record SQL participant and branch ID
    A->>S: Start branch and insert order
    A->>J: Record ledger participant and branch ID
    loop Record receivable, then collect payment
        A->>B: POST ledger entry with next sequence
        B->>P: Execute on the same live branch
        B-->>A: Work acknowledgement and receipt
    end
    Note over A: Root scope completes and is disposed
    A->>S: End and prepare
    S-->>A: Prepared
    A->>B: Request vote through sequence 2
    B->>P: Prepare transaction
    B-->>A: Prepared through sequence 2
    A->>J: Persist commit decision
    A->>S: Commit prepared branch
    S-->>A: Confirm commit
    A->>J: Acknowledge SQL participant
    A->>B: Deliver commit for the original branch ID
    B->>P: Commit prepared transaction
    B-->>A: Confirm commit
    A->>J: Acknowledge ledger participant
```

A crash just before the journal records commit leaves no durable decision. Recovery records rollback and resolves outstanding branches accordingly. A crash just after that write leaves a durable commit. Recovery delivers commit to participants with missing acknowledgements, including a participant that already applied it and lost its reply. In either case, `Complete` in the journal means all participants have acknowledged the recorded decision. [Recovery walkthrough](recovery-walkthrough.md) · [HTTP vote and recovery contract](http-participants.md#http-contract-and-recovery)
