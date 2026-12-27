using System.Data.Common;
using System.Transactions;
using XASharp;
using XASharp.Http;
using XASharp.Samples.HttpOrderServices;
using XASharp.SqlServer;
using XASharp.SystemTransactions;

var builder = WebApplication.CreateBuilder(args);
var token = Required("XA_SERVICE_TOKEN");
var identity = Required("XA_LEDGER_ID");
var role = Required("XA_SERVICE_ROLE");
var tables = Environment.GetEnvironmentVariable("XA_LEDGER_SCHEMA") is { Length: > 0 } schema
    ? new PostgresHttpTables($"{schema}.outcome", $"{schema}.request", $"{schema}.reply") : new();
if (role == "ledger")
{
    var participant = new PostgresHttpParticipant(identity, Required("XA_POSTGRES"), token, tables);
    builder.Services.AddSingleton(participant.DataSource);
    var ledgerApp = builder.Build();
    ledgerApp.UseRouting();
    ledgerApp.UseTransactionParticipant();
    ledgerApp.MapParticipantDecisions("/xa/v1/ledger", participant);
    ledgerApp.MapPost("/ledger/entries", async (DbDataSource ledger, LedgerWrite work, CancellationToken ct) =>
    {
        await using var db = ledger.CreateConnection();
        await db.OpenAsync(ct);
        using var command = db.CreateCommand();
        command.CommandText = work.Collect
            ? "UPDATE public.ledger SET cash=cash+@amount, receivable=receivable-@amount, postings=postings+1 WHERE run_id=@id RETURNING cash"
            : "INSERT INTO public.ledger (run_id,receivable) VALUES (@id,@amount) RETURNING cash";
        AddParameter(command, "id", work.OrderId);
        AddParameter(command, "amount", work.Amount);
        try
        {
            if (await command.ExecuteScalarAsync(ct) is not int cash) return Results.NotFound();
            return Results.Json(new LedgerReceipt(work.OrderId, cash), statusCode: work.Collect ? 200 : 201);
        }
        catch (DbException ex) when (ex.SqlState == "23514") { return Results.UnprocessableEntity(); }
    }).WithMetadata(participant);
    await ledgerApp.RunAsync();
    return;
}
if (role != "orders") throw new ArgumentException("Expected orders or ledger.");
var ledgerEndpoint = new Uri(Required("XA_LEDGER_URL"));
using var remote = new HttpTransactionResource("ledger", ledgerEndpoint, tables.Identify(identity), token);
using var coordinator = new TransactionCoordinator(Required("XA_JOURNAL"),
    [new SqlServerResource("orders", Required("XA_MSSQL")), remote],
    createJournalIfMissing: Environment.GetEnvironmentVariable("XA_CREATE_JOURNAL") == "1");
var adapter = new TransactionScopeAdapter(coordinator, TimeSpan.FromSeconds(45));
using var orders = adapter.CreateDataSource("orders");
builder.Services.AddHttpClient("ledger", http => http.Timeout = TimeSpan.FromSeconds(15))
    .AddTransactionEnlistment(adapter, remote, new Uri(ledgerEndpoint, "/ledger/entries"))
    .AddAsKeyed();
builder.Services.AddHostedService(services => new RecoveryWorker(coordinator, services.GetRequiredService<ILogger<RecoveryWorker>>()));
var app = builder.Build();
app.MapGet("/transactions/{id:guid}", (Guid id) => coordinator.GetStatus(id));
app.MapPost("/orders/{orderId:guid}", async (Guid orderId, OrderRequest request,
    [FromKeyedServices("ledger")] HttpClient ledgerClient, CancellationToken ct) =>
{
    Guid transactionId = default;
    int statusCode = 200;
    try
    {
        using var scope = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled);
        await using (var db = orders.CreateConnection())
        {
            await db.OpenAsync(ct);
            transactionId = adapter.CurrentTransactionId!.Value;
            using var command = db.CreateCommand();
            command.CommandText = "INSERT dbo.orders (run_id,requested) VALUES (@id,@amount)";
            AddParameter(command, "id", orderId);
            AddParameter(command, "amount", request.Amount);
            await command.ExecuteNonQueryAsync(ct);
        }
        await PostLedgerAsync(new LedgerWrite(orderId, request.Amount), 0);
        try
        {
            int amount = request.PostingAmount ?? request.Amount;
            await PostLedgerAsync(new LedgerWrite(orderId, amount, Collect: true), amount);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.UnprocessableEntity)
        {
            statusCode = 422; // The handler already vetoed the branch, including if this caller completes.
        }
        if (request.Complete) scope.Complete();
    }
    catch (Exception ex) when (transactionId != default &&
        ex is TransactionAbortedException or HttpRequestException or OperationCanceledException or IOException or InvalidDataException)
    {
        if (statusCode == 200) statusCode = 503;
        app.Logger.LogWarning("Order transaction {Transaction} did not complete", transactionId);
    }
    return Results.Json(coordinator.GetStatus(transactionId), statusCode: statusCode);

    async Task PostLedgerAsync(LedgerWrite work, int expectedCash)
    {
        using var response = await ledgerClient.PostAsJsonAsync("/ledger/entries", work, ct);
        response.EnsureSuccessStatusCode();
        if (await response.Content.ReadFromJsonAsync<LedgerReceipt>(ct) != new LedgerReceipt(orderId, expectedCash))
            throw new InvalidDataException("Unexpected ledger receipt.");
    }
});
await app.RunAsync();

static void AddParameter(DbCommand command, string name, object value)
{
    var parameter = command.CreateParameter();
    parameter.ParameterName = name;
    parameter.Value = value;
    command.Parameters.Add(parameter);
}

static string Required(string key) => Environment.GetEnvironmentVariable(key)
    ?? throw new InvalidOperationException($"Missing {key}.");
