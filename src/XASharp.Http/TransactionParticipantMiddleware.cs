using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.WebUtilities;

namespace XASharp.Http;

public static class TransactionParticipantMiddleware
{
    /// <summary>Install after routing and before business endpoints marked with a PostgresHttpParticipant.</summary>
    public static IApplicationBuilder UseTransactionParticipant(this IApplicationBuilder app) =>
        app.Use(async (context, next) =>
        {
            var participant = context.GetEndpoint()?.Metadata.GetMetadata<PostgresHttpParticipant>();
            if (participant == null) { await next(context); return; }
            var request = context.Request;
            var headers = request.Headers;
            int auth = participant.Authenticate(headers);
            if (auth != 200) { context.Response.StatusCode = auth; return; }
            if (!HttpMethods.IsPost(request.Method) || !request.HasJsonContentType() || headers.ContentEncoding.Count != 0 ||
                !Guid.TryParseExact(headers[VoteHeaders.Global], "N", out var global) ||
                !Guid.TryParseExact(headers[VoteHeaders.Branch], "N", out var branch) ||
                !long.TryParse(headers[VoteHeaders.Deadline], NumberStyles.None, CultureInfo.InvariantCulture, out long ms) ||
                ms is < 0 or > 253402300799999 ||
                !Enum.TryParse<IsolationLevel>(headers[VoteHeaders.Isolation], out var isolation))
            {
                context.Response.StatusCode = 400;
                return;
            }
            var ct = context.RequestAborted;
            byte[] bytes = new byte[VoteHeaders.BodyLimit + 1];
            int length = await request.Body.ReadAtLeastAsync(bytes, bytes.Length, throwOnEndOfStream: false, cancellationToken: ct);
            if (length > VoteHeaders.BodyLimit) { context.Response.StatusCode = 413; return; }
            var hash = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
            {
                Method = request.Method, Path = (request.PathBase + request.Path).Value, Query = request.QueryString.Value,
                request.ContentType, Deadline = ms, Isolation = isolation, Body = bytes.AsMemory(0, length)
            }));
            var id = new BranchId(global, branch);
            var deadline = DateTimeOffset.FromUnixTimeMilliseconds(ms);
            async Task<BusinessReply> Execute(System.Data.Common.DbConnection session)
            {
                using var imported = participant.Imported.Enter(session);
                var result = await Capture(context, next, bytes, length, ct);
                if (result.Successful) imported.Seal();
                return result;
            }
            bool ordered = headers.ContainsKey(VoteHeaders.Sequence);
            int sequence = 0;
            if (ordered && (!int.TryParse(headers[VoteHeaders.Sequence], NumberStyles.None, CultureInfo.InvariantCulture, out sequence) || sequence <= 0))
            {
                context.Response.StatusCode = 400;
                return;
            }
            var reply = ordered
                ? await participant.ExecuteWorkAsync(id, sequence, deadline, isolation, SHA256.HashData(hash), Execute, ct)
                : await participant.PrepareAsync(id, deadline, isolation, hash, true, Execute, ct);

            var response = context.Response;
            response.StatusCode = reply.Status;
            if (!string.IsNullOrEmpty(reply.ContentType)) response.ContentType = reply.ContentType;
            if (reply.Successful)
            {
                response.Headers[VoteHeaders.Global] = global.ToString("N");
                response.Headers[VoteHeaders.Branch] = branch.ToString("N");
                response.Headers[VoteHeaders.Participant] = participant.Identity;
                if (ordered) response.Headers[VoteHeaders.Sequence] = sequence.ToString(CultureInfo.InvariantCulture);
                else response.Headers[VoteHeaders.Vote] = "prepared";
            }
            if (reply.Body is { Length: > 0 }) await response.Body.WriteAsync(reply.Body, ct);
        });

    private static async Task<BusinessReply> Capture(HttpContext context, RequestDelegate next, byte[] requestBody, int length, CancellationToken ct)
    {
        var features = context.Features;
        var originalResponse = features.GetRequiredFeature<IHttpResponseFeature>();
        var originalBody = features.GetRequiredFeature<IHttpResponseBodyFeature>();
        var originalInput = context.Request.Body;
        using var input = new MemoryStream(requestBody, 0, length, writable: false);
        await using var output = new FileBufferingWriteStream(VoteHeaders.BodyLimit, VoteHeaders.BodyLimit, Path.GetTempPath);
        var buffered = new BufferedResponse(originalResponse);
        var body = new StreamResponseBodyFeature(output);
        try
        {
            context.Request.Body = input;
            features.Set<IHttpResponseFeature>(buffered);
            features.Set<IHttpResponseBodyFeature>(body);
            await next(context);
            await buffered.RunStartingCallbacks();
            await body.CompleteAsync();
            if (buffered.Headers.Keys.Any(k => !k.Equals("Content-Type", StringComparison.OrdinalIgnoreCase) &&
                                               !k.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("Transactional JSON endpoints support only content type and length response headers.");
            using var copy = new MemoryStream();
            await output.DrainBufferAsync(copy, ct);
            return new(buffered.StatusCode, buffered.Headers.ContentType.ToString(), copy.ToArray());
        }
        finally
        {
            features.Set(originalBody);
            features.Set(originalResponse);
            context.Request.Body = originalInput;
        }
    }

    private sealed class BufferedResponse(IHttpResponseFeature original) : HttpResponseFeature
    {
        private readonly Stack<(Func<object, Task> Callback, object State)> starting = new();
        public override void OnStarting(Func<object, Task> callback, object state) => starting.Push((callback, state));
        public override void OnCompleted(Func<object, Task> callback, object state) => original.OnCompleted(callback, state);
        internal async Task RunStartingCallbacks()
        {
            while (starting.TryPop(out var item)) await item.Callback(item.State);
        }
    }
}
