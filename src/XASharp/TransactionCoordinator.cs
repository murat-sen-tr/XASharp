namespace XASharp;

public sealed class TransactionCoordinator : IDisposable
{
    private readonly object registry = new();
    private readonly object recovery = new();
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

    internal RecoveryResult Deliver(Guid id)
    {
        var snapshot = Journal.Read(id);
        var decision = snapshot.Decision ?? throw new InvalidOperationException("Phase two requires a durable decision.");
        var errors = new List<string>();
        foreach (var participant in snapshot.Participants.Where(p => !p.Acknowledged))
        {
            try
            {
                var resource = Resource(participant.Resource);
                if (resource.RecoveryIdentity != participant.RecoveryIdentity)
                    throw new InvalidOperationException("Resource configuration no longer matches the journal.");
                resource.Resolve(participant.Branch, decision);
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
                if (Journal.Read(id).Decision is null) Journal.Decide(id, Decision.Rollback);
                results.Add(Deliver(id));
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
        lock (recovery) lock (registry)
        {
            if (active.Count != 0) throw new InvalidOperationException("Finish active transactions before closing the coordinator.");
            if (disposed) return;
            disposed = true;
            Journal.Dispose();
        }
    }
}
