using System.Data;
using System.Net.Http.Headers;
using System.Net.Http.Json;

namespace XASharp.Http;

public sealed record PrepareRequest<T>(DateTimeOffset Deadline, IsolationLevel Isolation, T Work);
public sealed record BranchReply(BranchId Branch, string Participant, string State);
internal sealed record WorkVote(BranchId Branch, string Participant, int LastSequence, string State);

/// <summary>Ordered work on a remote branch with an explicit prepare and repeatable phase-two delivery.</summary>
public class HttpTransactionResource : IMultiRequestTransactionResource<EnlistedHttpCall>, IDisposable
{
    private readonly HttpClient client;
    internal string Participant { get; }
    internal Uri Endpoint => client.BaseAddress!;
    internal AuthenticationHeaderValue Credential => client.DefaultRequestHeaders.Authorization!;
    public string Key { get; }
    public string RecoveryIdentity { get; }

    public HttpTransactionResource(string key, Uri endpoint, string participant, string token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentException.ThrowIfNullOrWhiteSpace(participant);
        ArgumentException.ThrowIfNullOrWhiteSpace(token);
        ArgumentNullException.ThrowIfNull(endpoint);
        if (!endpoint.IsAbsoluteUri || !(endpoint.Scheme == "https" || endpoint.Scheme == "http" && endpoint.IsLoopback))
            throw new ArgumentException("Use HTTPS or loopback HTTP for local testing.", nameof(endpoint));
        if (endpoint.UserInfo.Length != 0 || endpoint.Query.Length != 0 || endpoint.Fragment.Length != 0)
            throw new ArgumentException("Configure a fixed participant route without credentials or query parameters.", nameof(endpoint));
        Key = key;
        Participant = participant;
        var address = new Uri(endpoint.AbsoluteUri.TrimEnd('/') + "/");
        RecoveryIdentity = $"http-2pc-v1:{address}:{participant}";
        client = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false })
            { BaseAddress = address, Timeout = TimeSpan.FromSeconds(15) };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        client.DefaultRequestHeaders.Add("X-XA-Participant", participant);
    }

    Task IMultiRequestTransactionResource<EnlistedHttpCall>.ExecuteAsync(BranchId branch, int sequence, DateTimeOffset deadline,
        IsolationLevel isolation, EnlistedHttpCall call, CancellationToken token) => call(this, branch, sequence, deadline, isolation, token);

    void IMultiRequestTransactionResource<EnlistedHttpCall>.Prepare(BranchId branch, int lastSequence) =>
        RequestVoteAsync(branch, lastSequence).GetAwaiter().GetResult();

    private async Task RequestVoteAsync(BranchId id, int lastSequence)
    {
        using var response = await client.PostAsJsonAsync($"{id.GlobalId:N}/{id.Qualifier:N}/vote", lastSequence).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var vote = await response.Content.ReadFromJsonAsync<WorkVote>().ConfigureAwait(false);
        if (vote != new WorkVote(id, Participant, lastSequence, "prepared"))
            throw new InvalidDataException($"Missing prepared vote for {id} through operation {lastSequence}.");
    }

    public void Resolve(BranchId branch, Decision decision)
    {
        string action = decision switch { Decision.Commit => "commit", Decision.Rollback => "rollback", _ => throw new ArgumentOutOfRangeException(nameof(decision)) };
        SendAsync(branch, action, action, null, CancellationToken.None).GetAwaiter().GetResult();
    }

    private protected async Task SendAsync(BranchId id, string action, string expected, HttpContent? content, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{id.GlobalId:N}/{id.Qualifier:N}/{action}") { Content = content };
        using var response = await client.SendAsync(request, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var reply = await response.Content.ReadFromJsonAsync<BranchReply>(token).ConfigureAwait(false);
        if (reply != new BranchReply(id, Participant, expected))
            throw new InvalidDataException($"Unexpected {action} acknowledgement for branch {id}.");
    }

    public void Dispose() => client.Dispose();
}

public sealed class HttpTransactionResource<T>(string key, Uri endpoint, string participant, string token)
    : HttpTransactionResource(key, endpoint, participant, token), IRemoteTransactionResource<T>
{
    public Task PrepareAsync(BranchId branch, DateTimeOffset deadline, IsolationLevel isolation, T work, CancellationToken cancellationToken) =>
        SendAsync(branch, "prepare", "prepared", JsonContent.Create(new PrepareRequest<T>(deadline, isolation, work)), cancellationToken);
}
