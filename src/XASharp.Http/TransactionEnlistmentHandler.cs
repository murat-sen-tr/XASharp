using System.Data;
using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using XASharp.SystemTransactions;

namespace XASharp.Http;

public static class TransactionalHttpClientExtensions
{
    /// <summary>Configure a named or typed HttpClient for one participant's business route.</summary>
    public static IHttpClientBuilder AddTransactionEnlistment(this IHttpClientBuilder client,
        TransactionScopeAdapter adapter, HttpTransactionResource resource, Uri businessEndpoint)
    {
        ArgumentNullException.ThrowIfNull(businessEndpoint);
        return client.ConfigureHttpClient(http => http.BaseAddress = new Uri(businessEndpoint.GetLeftPart(UriPartial.Authority)))
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false })
            .AddHttpMessageHandler(() => new TransactionEnlistmentHandler(adapter, resource, businessEndpoint));
    }
}

internal delegate Task EnlistedHttpCall(HttpTransactionResource registered, BranchId branch, int sequence, DateTimeOffset deadline,
    IsolationLevel isolation, CancellationToken token);

internal static class VoteHeaders
{
    internal const string Global = "X-XA-Global", Branch = "X-XA-Branch", Participant = "X-XA-Participant",
        Deadline = "X-XA-Deadline", Isolation = "X-XA-Isolation", Vote = "X-XA-Vote", Sequence = "X-XA-Sequence";
    internal const int BodyLimit = 64 * 1024;
}

/// <summary>Attaches one authenticated JSON POST to the current coordinator before sending it.</summary>
internal sealed class TransactionEnlistmentHandler : DelegatingHandler
{
    private sealed class RejectedResponse(System.Net.HttpStatusCode status)
        : HttpRequestException($"Participant rejected the request with HTTP {(int)status}.");
    private readonly TransactionScopeAdapter adapter;
    private readonly HttpTransactionResource resource;
    private readonly Uri target;

    internal TransactionEnlistmentHandler(TransactionScopeAdapter adapter, HttpTransactionResource resource, Uri target)
    {
        ArgumentNullException.ThrowIfNull(adapter);
        if (!target.IsAbsoluteUri || target.GetLeftPart(UriPartial.Authority) != resource.Endpoint.GetLeftPart(UriPartial.Authority) ||
            target.Query != "" || target.Fragment != "" || target.UserInfo != "")
            throw new ArgumentException("The business endpoint must be a fixed route on the participant origin.", nameof(target));
        (this.adapter, this.resource, this.target) = (adapter, resource, target);
    }

    protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken token) =>
        SendAsync(request, token).GetAwaiter().GetResult();

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        HttpResponseMessage? response = null;
        try
        {
            await adapter.ExecuteRemoteAsync<EnlistedHttpCall>(resource.Key, async (registered, id, sequence, deadline, isolation, ct) =>
            {
                if (!ReferenceEquals(registered, resource) || request.RequestUri != target || request.RequestUri.UserInfo != "" ||
                    request.RequestUri.Fragment != "" || request.Method != HttpMethod.Post ||
                    !string.Equals(request.Content?.Headers.ContentType?.MediaType, "application/json", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("This client is configured for one transactional JSON POST route.");
                if (request.Headers.Any(h => h.Key.StartsWith("X-XA-", StringComparison.OrdinalIgnoreCase)) || request.Headers.Host != null)
                    throw new InvalidOperationException("The participant handler owns the routing and transaction headers.");
                await request.Content!.LoadIntoBufferAsync(VoteHeaders.BodyLimit, ct).ConfigureAwait(false);
                request.Headers.Authorization = resource.Credential;
                request.Headers.Add(VoteHeaders.Participant, resource.Participant);
                request.Headers.Add(VoteHeaders.Global, id.GlobalId.ToString("N"));
                request.Headers.Add(VoteHeaders.Branch, id.Qualifier.ToString("N"));
                var operation = sequence.ToString(CultureInfo.InvariantCulture);
                request.Headers.Add(VoteHeaders.Sequence, operation);
                request.Headers.Add(VoteHeaders.Deadline, deadline.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture));
                request.Headers.Add(VoteHeaders.Isolation, isolation.ToString());
                response = await base.SendAsync(request, ct).ConfigureAwait(false);
                await response.Content.LoadIntoBufferAsync(VoteHeaders.BodyLimit, ct).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode) throw new RejectedResponse(response.StatusCode);
                bool Matches(string name, string expected) =>
                    response.Headers.TryGetValues(name, out var values) && values.SequenceEqual([expected]);
                if (!Matches(VoteHeaders.Participant, resource.Participant) || !Matches(VoteHeaders.Global, id.GlobalId.ToString("N")) ||
                    !Matches(VoteHeaders.Branch, id.Qualifier.ToString("N")) || !Matches(VoteHeaders.Sequence, operation) ||
                    response.Headers.Contains(VoteHeaders.Vote))
                    throw new InvalidDataException("The HTTP response has no matching work acknowledgement.");
            }, token).ConfigureAwait(false);
            return response!;
        }
        // The coordinator has recorded a veto. The application can still inspect the HTTP error body.
        catch (RejectedResponse) when (response != null) { return response; }
        catch { response?.Dispose(); throw; }
    }
}
