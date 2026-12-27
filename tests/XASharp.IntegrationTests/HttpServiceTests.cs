using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using Dapper;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Npgsql;
using XASharp;
using XASharp.Http;
using XASharp.PostgreSql;
using XASharp.Samples.HttpOrderServices;
using Xunit;

namespace XASharp.IntegrationTests;

public sealed class HttpServicesTheoryAttribute : TheoryAttribute
{
    public HttpServicesTheoryAttribute()
    {
        if (!OperatingSystem.IsLinux() || Environment.GetEnvironmentVariable("SQLCLIENT_XA_TESTS") != "1" ||
            Environment.GetEnvironmentVariable("SQLCLIENT_XA_HTTP_TESTS") != "1")
            Skip = "Requires the opt-in Linux HTTP service fixture.";
    }
}

[Trait("Subject", "TransactionCoordinator")]
public sealed class HttpServiceTests
{
    public enum Scenario { Complete, OmitComplete, LosePrepareReply, CrashBeforeVoteDelivery, MissingVote, SecondWriteFails, RestartBetweenCalls }

    [HttpServicesTheory]
    [InlineData(Scenario.Complete)]
    [InlineData(Scenario.OmitComplete)]
    [InlineData(Scenario.SecondWriteFails)]
    [InlineData(Scenario.RestartBetweenCalls)]
    [InlineData(Scenario.MissingVote)]
    [InlineData(Scenario.LosePrepareReply)]
    [InlineData(Scenario.CrashBeforeVoteDelivery)]
    public async Task ServicesShareOneRecoverableDecision(Scenario scenario)
    {
        var sql = Environment.GetEnvironmentVariable("SQLCLIENT_XA_NESTED_ORDERS")!;
        var pg = Environment.GetEnvironmentVariable("SQLCLIENT_XA_NESTED_LEDGER")!;
        Assert.Equal("SqlXaOrdersTest", new SqlConnectionStringBuilder(sql).InitialCatalog);
        Assert.Equal("sqlxa_ledger_test", new NpgsqlConnectionStringBuilder(pg).Database);
        var order = Guid.NewGuid();
        var directory = Directory.CreateTempSubdirectory("http-xa-");
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        const string name = "test-ledger-v1";
        var identity = Environment.GetEnvironmentVariable("XA_LEDGER_SCHEMA") is { Length: > 0 } schema
            ? $"{name};{schema}.outcome,{schema}.request,{schema}.reply" : name;
        var shared = new Dictionary<string,string> { ["XA_SERVICE_TOKEN"] = token, ["XA_LEDGER_ID"] = name };
        Dictionary<string,string> ledgerEnv = new(shared) { ["XA_SERVICE_ROLE"] = "ledger", ["XA_POSTGRES"] = pg };
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = deadline.Token;
        using var web = new HttpClient { Timeout = TimeSpan.FromSeconds(50) };
        await using var b = await Service.Start(ledgerEnv, ct);
        // A always calls this forwarding endpoint. Only the test controls the fault.
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        await using var proxy = builder.Build();
        proxy.Urls.Add("http://127.0.0.1:0");
        var recoveryCase = scenario is Scenario.LosePrepareReply or Scenario.CrashBeforeVoteDelivery;
        var blockResolution = recoveryCase;
        var ownerStopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var prepared = new TaskCompletionSource<BranchReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        var work = new System.Collections.Concurrent.ConcurrentQueue<ObservedWork>();
        var proxyFailure = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        proxy.MapPost("/{**path}", async (HttpContext context) =>
        {
            try { await ForwardRequest(context); }
            catch (Exception ex) { proxyFailure.TrySetResult(ex); throw; }
        });
        async Task ForwardRequest(HttpContext context)
        {
            var path = context.Request.Path.Value!;
            bool business = path == "/ledger/entries";
            bool vote = path.EndsWith("/vote", StringComparison.Ordinal);
            if (!business && !vote && Volatile.Read(ref blockResolution))
            {
                context.Response.StatusCode = 503;
                return;
            }
            using var body = new MemoryStream();
            await context.Request.Body.CopyToAsync(body, ct);
            var payload = body.ToArray();
            var headers = context.Request.Headers.Where(h => h.Key.StartsWith("X-XA-", StringComparison.OrdinalIgnoreCase))
                .ToDictionary(h => h.Key, h => h.Value.ToString(), StringComparer.OrdinalIgnoreCase);
            async Task<HttpResponseMessage> Forward(byte[] bytes)
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, b.Address + path);
                request.Headers.Add("Authorization", context.Request.Headers.Authorization.ToString());
                foreach (var h in headers) request.Headers.Add(h.Key, h.Value);
                if (context.Request.ContentType is { } type)
                {
                    request.Content = new ByteArrayContent(bytes);
                    request.Content.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse(type);
                }
                return await web.SendAsync(request, ct);
            }
            using var response = await Forward(payload);
            if (business)
            {
                var id = new BranchId(Guid.Parse(headers["X-XA-Global"]), Guid.Parse(headers["X-XA-Branch"]));
                int sequence = int.Parse(headers["X-XA-Sequence"]);
                using var observer = new NpgsqlConnection(pg);
                Assert.False(await IsPrepared(observer, id));
                Assert.Equal(0, await observer.ExecuteScalarAsync<int>("SELECT count(*) FROM public.ledger WHERE run_id=@order", new { order }));
                ObservedSession? session = null;
                if (response.IsSuccessStatusCode)
                {
                    foreach (var name in new[] { "X-XA-Global", "X-XA-Branch", "X-XA-Sequence", "X-XA-Participant" })
                        Assert.Equal(headers[name], response.Headers.GetValues(name).Single());
                    Assert.False(response.Headers.Contains("X-XA-Vote"));
                    session = await observer.QuerySingleAsync<ObservedSession>("""
                        SELECT pid AS "Pid", backend_xid::text AS "Xid" FROM pg_stat_activity
                        WHERE datname=current_database() AND usename=current_user AND state='idle in transaction' AND backend_xid IS NOT NULL
                        """);
                    using var changed = await Forward("{}"u8.ToArray());
                    Assert.Equal(HttpStatusCode.Conflict, changed.StatusCode);
                    using var replay = await Forward(payload);
                    Assert.Equal(response.StatusCode, replay.StatusCode);
                    Assert.Equal(await response.Content.ReadAsByteArrayAsync(ct), await replay.Content.ReadAsByteArrayAsync(ct));
                }
                work.Enqueue(new(id, sequence, response.StatusCode, session, context.Request.ContentType!, payload, headers));
                if (scenario == Scenario.RestartBetweenCalls && sequence == 1)
                {
                    await b.Stop();
                    await b.Restart(ct);
                    using var replayAfterCrash = await Forward(payload);
                    Assert.Equal(HttpStatusCode.Conflict, replayAfterCrash.StatusCode);
                }
            }
            if (vote)
            {
                response.EnsureSuccessStatusCode();
                var reply = (await response.Content.ReadFromJsonAsync<ObservedVote>(ct))!;
                Assert.Equal(new ObservedVote(work.First().Branch, identity, 2, "prepared"), reply);
                using var observer = new NpgsqlConnection(pg);
                var preparedXid = await observer.QuerySingleAsync<string>("""
                    SELECT transaction::text FROM pg_prepared_xacts WHERE database=current_database() AND gid=@gid
                    """, new { gid = PostgresResource.PreparedTransactionId(reply.Branch) });
                Assert.Equal(work.First().Session!.Xid, preparedXid);
                using var replay = await Forward(payload);
                Assert.Equal(reply, await replay.Content.ReadFromJsonAsync<ObservedVote>(ct));
                using var wrongCount = await Forward("1"u8.ToArray());
                Assert.Equal(HttpStatusCode.Conflict, wrongCount.StatusCode);
                prepared.TrySetResult(new(reply.Branch, reply.Participant, reply.State));
                if (recoveryCase)
                {
                    if (scenario == Scenario.CrashBeforeVoteDelivery) await ownerStopped.Task.WaitAsync(ct);
                    context.Abort();
                    return;
                }
                if (scenario == Scenario.MissingVote)
                {
                    await context.Response.WriteAsJsonAsync(new { reply.Branch, reply.Participant, reply.LastSequence }, ct);
                    return;
                }
            }
            context.Response.StatusCode = (int)response.StatusCode;
            foreach (var header in response.Headers.Where(h => h.Key.StartsWith("X-XA-", StringComparison.OrdinalIgnoreCase)))
                context.Response.Headers[header.Key] = header.Value.Single();
            context.Response.ContentType = response.Content.Headers.ContentType?.ToString();
            await response.Content.CopyToAsync(context.Response.Body, ct);
        }
        await proxy.StartAsync(ct);
        var aEnv = new Dictionary<string,string>(shared)
        {
            ["XA_SERVICE_ROLE"] = "orders", ["XA_MSSQL"] = sql, ["XA_JOURNAL"] = Path.Combine(directory.FullName, "orders.db"),
            ["XA_CREATE_JOURNAL"] = "1", ["XA_LEDGER_URL"] = proxy.Urls.Single() + "/xa/v1/ledger"
        };
        await using var a = await Service.Start(aEnv, ct);
        await using var sqlObserver = new SqlConnection(sql);
        await using var pgObserver = new NpgsqlConnection(pg);
        var decision = scenario == Scenario.Complete ? Decision.Commit : Decision.Rollback;
        var submit = web.PostAsJsonAsync($"{a.Address}/orders/{order}",
            new OrderRequest(108, scenario != Scenario.OmitComplete, scenario == Scenario.SecondWriteFails ? 109 : null), ct);
        XASharp.TransactionStatus status;
        if (scenario == Scenario.CrashBeforeVoteDelivery)
        {
            var first = await Task.WhenAny(prepared.Task, submit, proxyFailure.Task).WaitAsync(ct);
            if (first == proxyFailure.Task) throw await proxyFailure.Task;
            Assert.Same(prepared.Task, first);
            var vote = await prepared.Task;
            await a.Stop();
            ownerStopped.SetResult();
            await Assert.ThrowsAsync<HttpRequestException>(() => submit);
            using var journal = new TransactionCoordinator(aEnv["XA_JOURNAL"], [], createJournalIfMissing: false);
            status = journal.GetStatus(vote.Branch.GlobalId);
            Assert.Null(status.Decision);
        }
        else
        {
            using var result = await submit;
            if (proxyFailure.Task.IsCompleted) throw await proxyFailure.Task;
            var expectedStatus = scenario switch
            {
                Scenario.LosePrepareReply or Scenario.MissingVote or Scenario.RestartBetweenCalls => HttpStatusCode.ServiceUnavailable,
                Scenario.SecondWriteFails => HttpStatusCode.UnprocessableEntity,
                _ => HttpStatusCode.OK
            };
            Assert.Equal(expectedStatus, result.StatusCode);
            status = (await result.Content.ReadFromJsonAsync<XASharp.TransactionStatus>(ct))!;
            Assert.Equal(decision, status.Decision);
        }
        var calls = work.ToArray();
        Assert.Equal(new[] { 1, 2 }, calls.Select(c => c.Sequence).ToArray());
        var id = calls[0].Branch;
        Assert.Equal(id, calls[1].Branch);
        Assert.Equal(HttpStatusCode.Created, calls[0].Status);
        Assert.NotNull(calls[0].Session);
        if (scenario == Scenario.SecondWriteFails) Assert.Equal(HttpStatusCode.UnprocessableEntity, calls[1].Status);
        else if (scenario == Scenario.RestartBetweenCalls) Assert.Equal(HttpStatusCode.Conflict, calls[1].Status);
        else
        {
            Assert.Equal(HttpStatusCode.OK, calls[1].Status);
            Assert.Equal(calls[0].Session, calls[1].Session);
        }
        bool shouldPrepare = scenario is not (Scenario.OmitComplete or Scenario.SecondWriteFails or Scenario.RestartBetweenCalls);
        Assert.Equal(shouldPrepare, prepared.Task.IsCompletedSuccessfully);
        Assert.Equal(2, status.Participants.Count);
        Assert.Equal(status.Id, id.GlobalId);
        Assert.Equal(id, Assert.Single(status.Participants, p => p.Resource == "ledger").Branch);
        if (recoveryCase)
        {
            Assert.False(status.Complete);
            Assert.False(Assert.Single(status.Participants, p => p.Resource == "ledger").Acknowledged);
            Assert.True(await IsPrepared(pgObserver, id));
            await AssertRows(0);
            await a.Stop();
            await b.Stop();
            await b.Restart(ct);
            Assert.True(await IsPrepared(pgObserver, id));
            Volatile.Write(ref blockResolution, false);
            aEnv["XA_CREATE_JOURNAL"] = "0";
            await a.Restart(ct); // Startup recovery must use the original journal and the HTTP endpoint.
            do
            {
                status = (await web.GetFromJsonAsync<XASharp.TransactionStatus>($"{a.Address}/transactions/{status.Id}", ct))!;
                if (!status.Complete) await Task.Delay(100, ct);
            } while (!status.Complete);
        }
        Assert.Equal(decision, status.Decision);
        Assert.True(status.Complete);
        Assert.All(status.Participants, p => Assert.True(p.Acknowledged));
        Assert.False(await IsPrepared(pgObserver, id));
        var url = $"{b.Address}/xa/v1/ledger/{id.GlobalId:N}/{id.Qualifier:N}/";
        using var direct = new HttpClient();
        using var unauthorized = await direct.PostAsync(url + "rollback", null, ct);
        Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);
        direct.DefaultRequestHeaders.Authorization = new("Bearer", token);
        direct.DefaultRequestHeaders.Add("X-XA-Participant", identity);
        using var repeated = await direct.PostAsync(url + (decision == Decision.Commit ? "commit" : "rollback"), null, ct);
        Assert.Equal(HttpStatusCode.OK, repeated.StatusCode);
        using var lateWork = new ByteArrayContent(calls[0].Payload);
        lateWork.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse(calls[0].ContentType);
        using var lateRequest = new HttpRequestMessage(HttpMethod.Post, b.Address + "/ledger/entries") { Content = lateWork };
        foreach (var h in calls[0].Headers) lateRequest.Headers.Add(h.Key, h.Value);
        using var late = await direct.SendAsync(lateRequest, ct);
        Assert.Equal(HttpStatusCode.Conflict, late.StatusCode);
        await AssertRows(decision == Decision.Commit ? 108 : 0);
        await sqlObserver.ExecuteAsync("DELETE dbo.orders WHERE run_id=@order", new { order });
        await pgObserver.ExecuteAsync("DELETE FROM public.ledger WHERE run_id=@order", new { order });
        await a.Stop();
        directory.Delete(true);

        async Task AssertRows(int expected)
        {
            var sqlValues = await sqlObserver.QueryAsync<int>("SELECT requested FROM dbo.orders WHERE run_id=@order", new { order });
            var pgValues = await pgObserver.QueryAsync<int>("SELECT cash FROM public.ledger WHERE run_id=@order", new { order });
            int[] values = expected == 0 ? [] : [expected];
            Assert.Equal(values, sqlValues.ToArray());
            Assert.Equal(values, pgValues.ToArray());
            if (expected != 0)
                Assert.Equal(1, await pgObserver.ExecuteScalarAsync<int>(
                    "SELECT postings FROM public.ledger WHERE run_id=@order AND receivable=0", new { order }));
        }
    }

    private sealed record ObservedSession(int Pid, string Xid);
    private sealed record ObservedWork(BranchId Branch, int Sequence, HttpStatusCode Status, ObservedSession? Session,
        string ContentType, byte[] Payload, Dictionary<string, string> Headers);
    private sealed record ObservedVote(BranchId Branch, string Participant, int LastSequence, string State);

    private static Task<bool> IsPrepared(NpgsqlConnection connection, BranchId id) =>
        connection.ExecuteScalarAsync<bool>("SELECT EXISTS (SELECT FROM pg_prepared_xacts WHERE gid=@gid AND database=current_database())",
            new { gid = PostgresResource.PreparedTransactionId(id) });

    private sealed class Service(Dictionary<string,string> settings) : IAsyncDisposable
    {
        private Process? process;
        public string Address { get; private set; } = "http://127.0.0.1:0";
        public static async Task<Service> Start(Dictionary<string,string> settings, CancellationToken ct)
        {
            var service = new Service(settings);
            try { await service.Restart(ct); return service; }
            catch { await service.Stop(); throw; }
        }

        public async Task Restart(CancellationToken ct)
        {
            var start = new ProcessStartInfo("dotnet") { UseShellExecute = false, RedirectStandardOutput = true };
            start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "XASharp.Samples.HttpOrderServices.dll"));
            start.Environment.Clear();
            foreach (var key in new[] { "PATH", "HOME", "DOTNET_ROOT", "TMPDIR", "XA_LEDGER_SCHEMA" })
                if (Environment.GetEnvironmentVariable(key) is { } value) start.Environment[key] = value;
            foreach (var (key, value) in settings) start.Environment[key] = value;
            start.Environment["ASPNETCORE_URLS"] = Address;
            start.Environment["DOTNET_PROCESSOR_COUNT"] = "2";
            process = Process.Start(start)!;
            var ready = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            process.OutputDataReceived += (_, line) =>
            {
                const string marker = "Now listening on: ";
                var offset = line.Data?.IndexOf(marker, StringComparison.Ordinal);
                if (offset >= 0) ready.TrySetResult(line.Data![(offset.Value + marker.Length)..].Trim());
                if (line.Data is null) ready.TrySetException(new IOException("Service exited before listening."));
            };
            process.BeginOutputReadLine();
            Address = await ready.Task.WaitAsync(TimeSpan.FromSeconds(35), ct);
        }

        public async Task Stop()
        {
            if (process is null) return;
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            process.Dispose();
            process = null;
        }
        public async ValueTask DisposeAsync() => await Stop();
    }
}
