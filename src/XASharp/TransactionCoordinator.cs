namespace XASharp;

public sealed class TransactionCoordinator : IDisposable
{
    private readonly object registry = new();
    private readonly object recovery = new();
    private readonly object purging = new();
    private readonly Dictionary<string, IRecoverableResource> resources;
    private readonly HashSet<Guid> active = [];
    private bool disposed;
    internal TransactionJournal Journal { get; }
    internal TimeProvider Clock { get; }

    public TransactionCoordinator(string journalPath, IEnumerable<ITransactionResource> resources, TimeProvider? clock = null,
        bool createJournalIfMissing = true) : this(journalPath, (IEnumerable<IRecoverableResource>)resources, clock, createJournalIfMissing) { }

    public TransactionCoordinator(string journalPath, IEnumerable<IRecoverableResource> resources, TimeProvider? clock = null,
        bool createJournalIfMissing = true)
    {
        this.resources = resources.ToDictionary(resource => resource.Key, StringComparer.Ordinal);
        foreach (string key in this.resources.Keys) ArgumentException.ThrowIfNullOrWhiteSpace(key);
        Clock = clock ?? TimeProvider.System;
        Journal = new(journalPath, createJournalIfMissing);
    }

    public ManagedTransaction Begin(TimeSpan timeout)
    {
        RejectAmbientScope();
        return BeginTransaction(timeout, null);
    }

    /// <summary>Begins a transaction under the caller's unique ID and isolation level.</summary>
    public ManagedTransaction Begin(Guid id, TimeSpan timeout, System.Data.IsolationLevel isolation)
    {
        if (id == Guid.Empty) throw new ArgumentException("Supply a unique transaction ID.", nameof(id));
        RejectAmbientScope();
        return BeginTransaction(timeout, isolation, id);
    }

    private static void RejectAmbientScope()
    {
        if (System.Transactions.Transaction.Current is not null)
            throw new NotSupportedException("Choose a single coordinator. Suppress the ambient TransactionScope before Begin.");
    }

    internal static void ValidateTimeout(TimeSpan timeout)
    {
        if (timeout <= TimeSpan.Zero || timeout > TimeSpan.FromMilliseconds(uint.MaxValue - 1))
            throw new ArgumentOutOfRangeException(nameof(timeout));
    }

    internal ManagedTransaction BeginTransaction(TimeSpan timeout, System.Data.IsolationLevel? isolation, Guid? suppliedId = null)
    {
        ValidateTimeout(timeout);
        lock (registry)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var id = suppliedId ?? Guid.NewGuid();
            var deadline = Clock.GetUtcNow() + timeout;
            Journal.Begin(id, deadline);
            active.Add(id);
            try { return new(this, id, deadline, timeout, isolation); }
            catch { active.Remove(id); throw; }
        }
    }

    public ConnectionLease Rent(string resource)
    {
        var tx = TransactionContext.Current;
        if (tx?.Coordinator != this) throw new InvalidOperationException("Enter a transaction owned by this coordinator.");
        return tx.Rent(resource);
    }

    public TransactionStatus GetStatus(Guid id) => Journal.Read(id);
    internal void Retire(Guid id) { lock (registry) active.Remove(id); }
    internal IRecoverableResource Resource(string key) => resources.TryGetValue(key, out var value)
        ? value : throw new KeyNotFoundException($"No resource registered for '{key}'.");

    private IRecoverableResource Resource(ParticipantStatus participant)
    {
        var resource = Resource(participant.Resource);
        return resource.RecoveryIdentity == participant.RecoveryIdentity ? resource
            : throw new InvalidOperationException("Resource configuration no longer matches the journal.");
    }

    private Decision Confirm(ParticipantStatus participant) => Resource(participant) is ILastResource last
        ? last.Confirm(participant.Branch)
        : throw new InvalidOperationException("The journaled last resource is registered as a different kind of resource.");

    internal RecoveryResult Deliver(Guid id)
    {
        var snapshot = Journal.Read(id);
        var decision = snapshot.Decision ?? throw new InvalidOperationException("Phase two requires a durable decision.");
        var errors = new List<string>();
        foreach (var participant in snapshot.Participants.Where(p => !p.Acknowledged))
        {
            try
            {
                // A commit is only ever recorded after the last resource has committed, so there is nothing left to deliver.
                var resource = Resource(participant);
                if (!participant.LastResource) resource.Resolve(participant.Branch, decision);
                else if (decision != Decision.Commit && Confirm(participant) != decision)
                    throw new InvalidOperationException($"The last resource contradicts the recorded {decision}.");
                Journal.Acknowledge(participant.Branch);
            }
            catch (Exception ex) { errors.Add($"{participant.Resource}: {ex.Message}"); }
        }
        return new(Journal.Read(id), errors);
    }

    public IReadOnlyList<RecoveryResult> RecoverPending()
    {
        lock (recovery)
        {
            Guid[] abandoned;
            lock (registry)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                abandoned = Journal.Pending().Where(id => !active.Contains(id)).ToArray();
            }
            var results = new List<RecoveryResult>();
            foreach (var id in abandoned)
            {
                var status = Journal.Read(id);
                if (status.Decision is null)
                {
                    var decision = Decision.Rollback;
                    if (status.Participants.SingleOrDefault(p => p.LastResource) is { } last)
                    {
                        // The last resource may have committed before the decision was journaled. Ask it before presuming rollback.
                        try { decision = Confirm(last); }
                        catch (Exception ex)
                        {
                            results.Add(new(status, [$"{last.Resource}: {ex.Message}"]));
                            continue;
                        }
                    }
                    Journal.Decide(id, decision);
                }
                results.Add(Deliver(id));
            }
            return results;
        }
    }

    /// <summary>
    /// Deletes finished transactions from every target and then from the journal, oldest first. A transaction qualifies once
    /// it has been complete and past its deadline for <paramref name="retention"/>; completion counts from the first purge
    /// that observes it. Pending, active and younger transactions stay, and so does any transaction with a resource that
    /// is not an <see cref="IForgettableResource"/>. Returns one result per transaction attempted, at most
    /// <paramref name="maxTransactions"/>; a result with errors stays in the journal and is attempted again by a later call.
    /// </summary>
    public IReadOnlyList<RecoveryResult> PurgeCompleted(TimeSpan retention, int maxTransactions = int.MaxValue)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(retention, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxTransactions, 1);
        lock (purging)
        {
            Guid[] expired;
            lock (registry)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                var now = Clock.GetUtcNow();
                Journal.StampCompleted(now);
                expired = Journal.Expired(now - retention).Where(id => !active.Contains(id)).ToArray();
            }
            var results = new List<RecoveryResult>();
            // A target that failed once is likely down. Its other transactions wait for the next call instead of each timing out.
            // The identity keeps transactions of a resource that has since moved from holding back its current ones.
            var failed = new HashSet<(string, string)>();
            foreach (var id in expired)
            {
                if (results.Count == maxTransactions) break;
                var status = Journal.Read(id);
                if (status.Participants.Any(p => failed.Contains((p.Resource, p.RecoveryIdentity)) ||
                    resources.TryGetValue(p.Resource, out var resource) && resource is not IForgettableResource)) continue;
                var errors = new List<string>();
                foreach (var participant in status.Participants)
                {
                    try { ((IForgettableResource)Resource(participant)).Forget(participant.Branch); }
                    catch (Exception ex)
                    {
                        failed.Add((participant.Resource, participant.RecoveryIdentity));
                        errors.Add($"{participant.Resource}: {ex.Message}");
                        break;
                    }
                }
                if (errors.Count == 0 && !Journal.Forget(id)) errors.Add("The journal no longer holds this transaction as complete.");
                results.Add(new(status, errors));
            }
            return results;
        }
    }

    public async Task RunRecoveryAsync(TimeSpan interval, Action<RecoveryResult> observe, CancellationToken stop)
    {
        ArgumentNullException.ThrowIfNull(observe);
        using var timer = new PeriodicTimer(interval, Clock);
        do
        {
            stop.ThrowIfCancellationRequested();
            foreach (var result in RecoverPending()) observe(result);
        } while (await timer.WaitForNextTickAsync(stop).ConfigureAwait(false));
    }

    public void Dispose()
    {
        lock (recovery) lock (purging) lock (registry)
        {
            if (active.Count != 0) throw new InvalidOperationException("Finish active transactions before closing the coordinator.");
            if (disposed) return;
            disposed = true;
            Journal.Dispose();
        }
    }
}
