# SQL Server and PostgreSQL in two HTTP services

A owns the global decision and SQLite journal. A writes to SQL Server and sends successive JSON POSTs to B using the same configured `HttpClient`. B opens a `ScopeConnection` from its injected `DbDataSource`. The handler and middleware carry the branch across HTTP. Only A has a .NET ambient transaction.

## Integrating service A

Configure SQL Server XA and install its outcome tables. Register the SQL resource and the HTTP participant with one coordinator. Give A stable business and phase-two URLs on the same origin, B's identity and a credential. Register the named business client at startup and inject it as an ordinary `HttpClient`. [Database setup](sqlserver-configuration.md)

```csharp
using var ledger = new HttpTransactionResource("ledger", decisionEndpoint, ledgerIdentity, token);
using var owner = new TransactionCoordinator(journalPath,
    [new SqlServerResource("orders", sqlConnectionString), ledger], createJournalIfMissing: firstInstallation);
var adapter = new TransactionScopeAdapter(owner, TimeSpan.FromSeconds(45));
using var orders = adapter.CreateDataSource("orders");
builder.Services.AddHttpClient("ledger", http => http.Timeout = TimeSpan.FromSeconds(15))
    .AddTransactionEnlistment(adapter, ledger, new Uri(decisionEndpoint, "/ledger/entries"))
    .AddAsKeyed();

// Inject [FromKeyedServices("ledger")] HttpClient ledgerClient into the request handler.
using (var scope = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
{
    await using (var db = orders.CreateConnection())
    {
        await db.OpenAsync(ct);
        await WriteOrderAsync(db, orderId, amount, ct);
    }
    using var receipt = await ledgerClient.PostAsJsonAsync("/ledger/entries", new LedgerWrite(orderId, amount), ct);
    receipt.EnsureSuccessStatusCode();
    using var settlement = await ledgerClient.PostAsJsonAsync("/ledger/entries", new LedgerWrite(orderId, amount, Collect: true), ct);
    settlement.EnsureSuccessStatusCode();
    scope.Complete();
}
```

The `DelegatingHandler` enlists B in the journal before the first dispatch. Each call on this resource reuses its branch ID and adds the next sequence number, starting at 1. Await each call before sending another on the same branch. Overlapping sends veto the transaction. An HTTP error or invalid work acknowledgement also vetoes the transaction, even when application code handles the error and calls `Complete()`. The coordinator uses a separate client for prepare and decision delivery. Host `RunRecoveryAsync` and reopen the original persistent journal with `createJournalIfMissing: false` after restart. Give one coordinator exclusive ownership.

## Integrating service B

Enable PostgreSQL prepared transactions. Install the [outcome table](../sql/postgres-branch-outcomes.sql), [HTTP registration](../sql/postgres-http-participant.sql) and [ordered work migration](../sql/postgres-http-work.sql). Grant SELECT and INSERT on the outcome and registration tables and `UPDATE (prepared_through)` on `public.xa_http_request`. Existing installations can apply the ordered work migration before upgrading B, then upgrade A. Keep the [response table](../sql/postgres-http-replies.sql) and its existing SELECT, INSERT and UPDATE permissions when serving earlier single-request middleware clients. Size the database for one open session per active branch and configure `max_prepared_transactions` for outstanding prepared branches.

Register the participant's data source in DI, install the middleware after routing, and tag the business endpoint with the participant. Use the same participant, identity and database for the decision endpoints. Use authenticated HTTPS between hosts. The client also supports HTTP over loopback for local tests.

```csharp
var ledger = new PostgresHttpParticipant(ledgerIdentity, pgConnectionString, token);
builder.Services.AddSingleton(ledger.DataSource);
var app = builder.Build();
app.UseRouting();
app.UseTransactionParticipant();
app.MapParticipantDecisions("/xa/v1/ledger", ledger);
app.MapPost("/ledger/entries", async (DbDataSource source, LedgerWrite work, CancellationToken ct) =>
{
    await using var db = source.CreateConnection();
    await db.OpenAsync(ct);
    var cash = await ApplyLedgerWriteAsync(db, work, ct);
    return Results.Json(new LedgerReceipt(work.OrderId, cash), statusCode: work.Collect ? 200 : 201);
}).WithMetadata(ledger);
```

All transactional writes in B must use the injected source within the request. Opening joins the authenticated incoming PostgreSQL branch. Closing releases the logical connection and keeps the physical transaction available for prepare. The endpoint must release its connections and readers before returning success. Unused branches, outstanding connections and failed command cleanup veto prepare. The imported context expires as the endpoint finishes. Keep transaction-control SQL and independent commits out of the business handler.

B retains the same physical PostgreSQL session between requests. Each request gets a fresh logical connection and can see earlier writes in that branch. Other database sessions see the rows after commit. Route ordered work and prepare to the B process holding the live session. Its deadline timer releases an abandoned idle branch. A running endpoint releases its session as it unwinds. A B process restart before prepare loses the open PostgreSQL transaction. A durable first-work registration prevents a new process from silently starting over. A must roll back that global transaction. Once prepared, the branch survives B process termination. [PostgreSQL PREPARE TRANSACTION](https://www.postgresql.org/docs/18/sql-prepare-transaction.html)

## HTTP contract and recovery

Each business POST carries a bearer credential and `X-XA-Participant`, `X-XA-Global`, `X-XA-Branch`, `X-XA-Isolation`, `X-XA-Deadline` (Unix milliseconds) and `X-XA-Sequence`. Each successful business response echoes participant, global ID, branch and operation sequence. The exact last operation can be replayed while the branch is open. B returns its cached response without executing the endpoint again. Conflicting bytes, stale sequences and gaps receive HTTP 409. The fingerprint includes method, path, query, content type, deadline, isolation and exact request bytes. Each configured client sends to its fixed route. Request and response bodies are limited to 64 KiB each. Business responses carry status, content type and body.

When A's root scope requests commit, A prepares SQL Server and posts the last acknowledged operation number to `/{globalId}/{branchId}/vote`. B checks its sequence, records the count on its control connection and executes `PREPARE TRANSACTION` once. The reply names the participant, branch, last sequence and prepared state. Repeat votes require a matching count and a matching GID in `pg_prepared_xacts`. A records commit after all participants have voted. Omitting completion or encountering a business error selects rollback and releases unprepared sessions.

Phase two still uses `POST /xa/v1/ledger/{globalId}/{branchId}/commit` or `/rollback`. Each acknowledgement identifies the branch, participant and confirmed decision. The PostgreSQL outcome row lets B reconcile a missing GID following a lost phase-two reply. An abort marker fences delayed prepare. The earlier explicit `ExecuteRemoteAsync` and `MapPostgresParticipant<T>` API remains available.

If B prepared but its HTTP reply was lost, A marks the transaction rollback-only. On root disposal A records rollback. If A dies before recording a decision, the exclusive recovery owner selects rollback using the durable roster. If a commit decision was already recorded, recovery keeps delivering commit. A missing GID alone cannot establish that either outcome occurred. Query `coordinator.GetStatus(id)` for the global decision, participant acknowledgements and completion. The sample exposes that information at `GET /transactions/{id}`.

Keep the PostgreSQL protocol tables and the original journal throughout the recovery and replay window. A prepared participant waits for A's durable decision during outages. Recovery needs the original writable databases. Repointing B to a different database under the same participant identity violates that assumption.

Retry phase two with the original IDs. Retrying an entire customer request with a fresh global ID is a separate business-idempotency concern. The scope covers transactional database writes. HTTP calls, emails and other effects performed inside the business handler have their own delivery semantics.

## Running the sample

The [sample](../samples/XASharp.Samples.HttpOrderServices/Program.cs) has two roles. Start a separate process for each role and set `ASPNETCORE_URLS` to its listening address.

| Setting | A (orders) | B (ledger) |
| --- | --- | --- |
| `XA_SERVICE_ROLE` | `orders` | `ledger` |
| `XA_SERVICE_TOKEN`, `XA_LEDGER_ID` | Participant credential and stable identity | Same credential and identity |
| Database | `XA_MSSQL` | `XA_POSTGRES` |
| Coordinator | `XA_JOURNAL`, `XA_LEDGER_URL` including the route prefix | — |
| Initial provisioning | `XA_CREATE_JOURNAL=1` on first installation. Omit on restart. | — |

Submit `POST /orders/{orderId}` to A with JSON `{"amount":108,"complete":true}`. The first ledger call records a receivable and the second collects it. Set `complete` to false to omit the root vote. To exercise a database failure in the second call, send `{"amount":108,"postingAmount":109,"complete":true}`. PostgreSQL rejects the overdraft and both databases roll back. The sample's order and ledger tables are created by the Linux fixture.

From the repository root, the opt-in fixture starts disposable SQL Server and PostgreSQL containers. It runs A and B as separate Kestrel processes inside the Linux test container. Only the observer has credentials for both databases. The proxy that drops an HTTP reply exists only in the tests.

```sh
ACCEPT_EULA=Y python3 tests/XASharp.IntegrationTests/fixtures/run_nested_scopes.py --http-services
```

The fixture covers two-call commit, omitted completion, a second-call database constraint error, a B restart between calls, a missing prepare vote, a lost prepare response and an A crash before vote delivery. An independent connection reads the backend PID and transaction ID from `pg_stat_activity` after each successful POST. It compares the transaction ID to the one stored under the branch GID in `pg_prepared_xacts` during prepare. Separate readers check the business rows on both servers after resolution. [Linux integration tests](../tests/XASharp.IntegrationTests/HttpServiceTests.cs) and [PostgreSQL monitoring views](https://www.postgresql.org/docs/18/monitoring-stats.html#MONITORING-PG-STAT-ACTIVITY-VIEW).
