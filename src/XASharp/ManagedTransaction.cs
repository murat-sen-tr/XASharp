using System.Data;
using System.Data.Common;

namespace XASharp;

public sealed class ManagedTransaction : IDisposable
{
    private sealed class Entry(BranchId id, ITransactionBranch branch)
    {
        public BranchId Id { get; } = id;
        public ITransactionBranch Branch { get; } = branch;
        public bool Leased { get; set; }
        public volatile bool Disconnected;
        public void Observe(object sender, StateChangeEventArgs args)
        {
            if (args.CurrentState is ConnectionState.Closed or ConnectionState.Broken) Disconnected = true;
        }
    }

    // The caller's local transaction. It never prepares: its commit decides the global transaction.
    private sealed class LastBranch(ILastResource resource, BranchId id, DbConnection connection, DbTransaction local) : ITransactionBranch
    {
        private bool disposed;
        public BranchId Id => id;
        public DbConnection Connection => connection;
        public void Attach() => resource.Attach(id, connection, local);
        public void Commit() => resource.Commit(id, connection, local);
        public Decision Confirm() => resource.Confirm(id);
        public PrepareVote Prepare() => throw new InvalidOperationException("A last resource does not vote.");
        public void EndForRollback()
        {
            if (!disposed) local.Rollback();
        }
        public void Dispose()
        {
            // A second disposal could reach the provider's session after its pool has handed it to someone else.
            if (disposed) return;
            disposed = true;
            try { local.Dispose(); }
            finally { connection.Dispose(); }
        }
    }

    private readonly object gate = new();
    private readonly Dictionary<string, Entry> entries = new(StringComparer.Ordinal);
    private sealed class RemoteEntry(BranchId id, Action<BranchId, int>? prepare)
    {
        public BranchId Id { get; } = id;
        public Action<BranchId, int>? Prepare { get; } = prepare;
        public int Sequence { get; set; }
        public bool Busy { get; set; }
    }
    private readonly Dictionary<string, RemoteEntry> remoteRequests = new(StringComparer.Ordinal);
    private LastBranch? last;
    private int pendingRequests;
    private readonly ITimer timer;
    private readonly IsolationLevel? isolation;
    private Exception? rollbackReason;
    private bool abortOnRelease;
    private bool finished;

    public Guid Id { get; }
    public DateTimeOffset Deadline { get; }
    internal TransactionCoordinator Coordinator { get; }

    internal ManagedTransaction(TransactionCoordinator coordinator, Guid id, DateTimeOffset deadline, TimeSpan timeout, IsolationLevel? isolation)
    {
        Coordinator = coordinator;
        Id = id;
        Deadline = deadline;
        this.isolation = isolation;
        timer = coordinator.Clock.CreateTimer(_ => Expire(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        timer.Change(timeout, Timeout.InfiniteTimeSpan);
    }

    public IDisposable Enter()
    {
        lock (gate) { EnsureActive(); return TransactionContext.Enter(this); }
    }

    public void SetRollbackOnly(string reason)
    {
        lock (gate) { EnsureActive(); rollbackReason ??= new InvalidOperationException(reason); }
    }

    public ConnectionLease Rent(string resourceKey)
    {
        lock (gate)
        {
            EnsureActive();
            CheckDeadline();
            if (rollbackReason is not null) throw new InvalidOperationException("Transaction is rollback-only.", rollbackReason);
            if (!entries.TryGetValue(resourceKey, out var entry))
            {
                var resource = Coordinator.Resource(resourceKey) as ITransactionResource
                    ?? throw new InvalidOperationException("A remote participant does not expose a local connection.");
                var branch = new BranchId(Id, Guid.NewGuid());
                try
                {
                    var isolated = resource as IIsolatedTransactionResource;
                    if (isolation.HasValue && isolated is null)
                        throw new NotSupportedException($"Resource '{resourceKey}' cannot apply scope isolation.");
                    Coordinator.Journal.Enlist(resource, branch);
                    var remaining = Deadline - Coordinator.Clock.GetUtcNow();
                    entry = new(branch, isolation.HasValue ? isolated!.Start(branch, remaining, isolation.Value) : resource.Start(branch, remaining));
                    entries.Add(resourceKey, entry);
                    entry.Branch.Connection.StateChange += entry.Observe;
                    CheckDeadline();
                    if (rollbackReason is not null) throw rollbackReason;
                }
                catch (Exception ex) { rollbackReason ??= ex; throw; }
            }
            if (entry.Disconnected) throw new InvalidOperationException("The enlisted physical connection was closed.");
            if (entry.Leased) throw new InvalidOperationException($"Resource '{resourceKey}' already has a live lease.");
            entry.Leased = true;
            return new(entry.Branch.Connection, () => Release(entry));
        }
    }

    /// <summary>
    /// Enlists the caller's open connection and local transaction as the resource whose commit decides this transaction.
    /// A call that fails before the participant is journaled (invalid arguments, an unknown or already enlisted resource,
    /// a transaction that is finished, expired or rollback-only, a failed journal write) leaves the connection with the
    /// caller. After that, ownership passes to this transaction even when enlistment fails: use the connection through <see cref="Rent"/>,
    /// and do not commit or roll back directly.
    /// </summary>
    public void EnlistLast(string resourceKey, DbConnection connection, DbTransaction transaction)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(transaction);
        if (!IsActive(transaction, connection))
            throw new ArgumentException("Supply an open connection with its own active local transaction.", nameof(transaction));
        lock (gate)
        {
            EnsureActive();
            CheckDeadline();
            if (rollbackReason is not null) throw new InvalidOperationException("Transaction is rollback-only.", rollbackReason);
            var resource = Coordinator.Resource(resourceKey) as ILastResource
                ?? throw new InvalidOperationException($"Resource '{resourceKey}' cannot be a last resource.");
            if (last is not null) throw new InvalidOperationException("The transaction already has a last resource.");
            if (entries.ContainsKey(resourceKey) || remoteRequests.ContainsKey(resourceKey))
                throw new InvalidOperationException($"Resource '{resourceKey}' is already enlisted.");
            try
            {
                // The roster comes first: recovery must know which marker to look for before one can exist.
                var branch = new BranchId(Id, Guid.NewGuid());
                Coordinator.Journal.Enlist(resource, branch, lastResource: true);
                last = new(resource, branch, connection, transaction);
                var entry = new Entry(branch, last);
                entries.Add(resourceKey, entry);
                connection.StateChange += entry.Observe;
                last.Attach();
                CheckDeadline();
                if (rollbackReason is not null) throw rollbackReason;
            }
            catch (Exception ex) { rollbackReason ??= ex; throw; }
        }
    }

    private static bool IsActive(DbTransaction transaction, DbConnection connection)
    {
        try
        {
            // Npgsql keeps Connection after completion. Both providers refuse IsolationLevel on a finished transaction.
            _ = transaction.IsolationLevel;
            return transaction.Connection == connection && connection.State == ConnectionState.Open;
        }
        catch (InvalidOperationException) { return false; }
    }

    private void Release(Entry entry)
    {
        lock (gate)
        {
            entry.Leased = false;
            if (entry.Disconnected) rollbackReason ??= new InvalidOperationException("An enlisted connection was closed by its borrower.");
            CheckDeadline();
            if (abortOnRelease && !HasLeases()) Finish(commitRequested: false);
        }
    }

    internal async Task ExecuteRemoteAsync<T>(string key, T work, CancellationToken token)
    {
        RemoteEntry entry;
        IRemoteTransactionResource<T>? single;
        IMultiRequestTransactionResource<T>? multi;
        lock (gate)
        {
            EnsureActive();
            CheckDeadline();
            if (rollbackReason is not null) throw new InvalidOperationException("Transaction is rollback-only.", rollbackReason);
            try
            {
                token.ThrowIfCancellationRequested();
                var resource = Coordinator.Resource(key);
                single = resource as IRemoteTransactionResource<T>;
                multi = resource as IMultiRequestTransactionResource<T>;
                if (single is null && multi is null) throw new InvalidOperationException($"Resource '{key}' cannot execute this request.");
                if (!remoteRequests.TryGetValue(key, out entry!))
                {
                    entry = new RemoteEntry(new BranchId(Id, Guid.NewGuid()), multi is null ? null : multi.Prepare);
                    Coordinator.Journal.Enlist(resource, entry.Id);
                    remoteRequests.Add(key, entry);
                }
                else if (entry.Busy || multi is null || entry.Prepare is null)
                    throw new InvalidOperationException($"Resource '{key}' cannot accept another request in this state.");
                entry.Sequence = checked(entry.Sequence + 1);
                entry.Busy = true;
                pendingRequests++;
            }
            catch (Exception ex) { rollbackReason ??= ex; throw; }
        }
        try
        {
            if (multi is not null)
                await multi.ExecuteAsync(entry.Id, entry.Sequence, Deadline, isolation!.Value, work, token).ConfigureAwait(false);
            else
                await single!.PrepareAsync(entry.Id, Deadline, isolation!.Value, work, token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            lock (gate) rollbackReason ??= ex;
            throw;
        }
        finally
        {
            lock (gate)
            {
                pendingRequests--;
                entry.Busy = false;
                CheckDeadline();
                if (abortOnRelease && !HasLeases()) Finish(commitRequested: false);
            }
        }
    }

    public void Commit() { lock (gate) Finish(commitRequested: true); }
    public void Rollback() { lock (gate) Finish(commitRequested: false); }

    private void Finish(bool commitRequested)
    {
        EnsureActive();
        if (HasLeases()) throw new InvalidOperationException("Return all connection leases before completing the transaction.");
        finished = true;
        timer.Dispose();
        Exception? failure = null;
        try
        {
            foreach (var entry in entries.Values)
            {
                entry.Branch.Connection.StateChange -= entry.Observe;
                if (entry.Disconnected) rollbackReason ??= new InvalidOperationException("An enlisted physical connection was lost.");
            }
            if (commitRequested) Prepare();
            var decision = commitRequested && rollbackReason is null ? CommitLast() : Decision.Rollback;

            // Once the decision write is attempted, an I/O error must be resolved by rereading the journal.
            Coordinator.Journal.Decide(Id, decision);
            if (decision == Decision.Rollback)
            {
                foreach (var entry in entries.Values)
                {
                    try { entry.Branch.EndForRollback(); }
                    catch { /* Independent Resolve below must still confirm the outcome. */ }
                }
            }
            CloseBranches();
            var result = Coordinator.Deliver(Id);
            if (!result.Status.Complete)
                throw new InvalidOperationException(string.Join(Environment.NewLine, result.Errors));
        }
        catch (Exception ex) { failure = ex; }
        finally
        {
            try { CloseBranches(); }
            catch (Exception ex) { failure = failure is null ? ex : new AggregateException(failure, ex); }
            finally { Coordinator.Retire(Id); }
        }
        if (failure is not null) throw new RecoveryRequiredException(Id, failure);
        if (commitRequested && rollbackReason is not null)
            throw new InvalidOperationException($"Transaction {Id} was rolled back.", rollbackReason);
    }

    // Every other participant is prepared. An exception from here leaves the transaction undecided for recovery.
    private Decision CommitLast()
    {
        if (last is null) return Decision.Commit;
        try
        {
            last.Commit();
            return Decision.Commit;
        }
        catch (Exception ex)
        {
            // The error does not say whether the commit reached the server. Only the marker does, and this session may lock it.
            try { last.Dispose(); }
            catch { /* Confirm uses its own connection and refuses to decide while the marker is locked. */ }
            var decision = last.Confirm();
            if (decision != Decision.Commit) rollbackReason ??= ex;
            return decision;
        }
    }

    private void Prepare()
    {
        try
        {
            CheckDeadline();
            foreach (var entry in entries.Values)
            {
                if (rollbackReason is not null) return;
                if (entry.Branch == last) continue;
                switch (entry.Branch.Prepare())
                {
                    case PrepareVote.ReadOnly: Coordinator.Journal.Acknowledge(entry.Id); break;
                    case PrepareVote.Prepared: break;
                    default: throw new InvalidOperationException("Resource returned an invalid prepare vote.");
                }
                CheckDeadline();
            }
            foreach (var remote in remoteRequests.Values)
            {
                if (rollbackReason is not null) return;
                remote.Prepare?.Invoke(remote.Id, remote.Sequence);
                CheckDeadline();
            }
        }
        catch (Exception ex) { rollbackReason ??= ex; }
    }

    private void CloseBranches()
    {
        var errors = new List<Exception>();
        foreach (var entry in entries.Values)
        {
            try { entry.Branch.Dispose(); }
            catch (Exception ex) { errors.Add(ex); }
        }
        entries.Clear();
        if (errors.Count > 0) throw new AggregateException(errors);
    }

    private void CheckDeadline()
    {
        if (Coordinator.Clock.GetUtcNow() < Deadline) return;
        rollbackReason ??= new TimeoutException($"Transaction {Id} reached its deadline.");
        abortOnRelease = true;
    }

    private bool HasLeases() => pendingRequests != 0 || entries.Values.Any(entry => entry.Leased);
    private void EnsureActive() => ObjectDisposedException.ThrowIf(finished, this);

    private void Expire()
    {
        lock (gate)
        {
            if (finished) return;
            abortOnRelease = true;
            rollbackReason ??= new TimeoutException($"Transaction {Id} reached its deadline.");
            if (!HasLeases())
            {
                try { Finish(commitRequested: false); }
                catch (RecoveryRequiredException) { /* The recovery service revisits the journal entry. */ }
            }
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (finished) return;
            abortOnRelease = true;
            rollbackReason ??= new InvalidOperationException("Transaction disposed without commit.");
            if (!HasLeases()) Finish(commitRequested: false);
        }
    }
}
