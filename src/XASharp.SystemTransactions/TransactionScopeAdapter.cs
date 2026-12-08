using System.Collections.Concurrent;
using System.Data.Common;
using System.Transactions;

namespace XASharp.SystemTransactions;

/// <summary>Opens logical connections on branches owned by the current local TransactionScope.</summary>
public sealed class TransactionScopeAdapter
{
    private readonly TransactionCoordinator coordinator;
    private readonly TimeSpan branchTimeout;
    private readonly ConcurrentDictionary<string, Lazy<Participant>> participants = new();

    public TransactionScopeAdapter(TransactionCoordinator coordinator, TimeSpan branchTimeout)
    {
        ArgumentNullException.ThrowIfNull(coordinator);
        TransactionCoordinator.ValidateTimeout(branchTimeout);
        this.coordinator = coordinator;
        this.branchTimeout = branchTimeout;
    }

    /// <summary>Available after the first connection is opened, until this scope completes.</summary>
    public Guid? CurrentTransactionId =>
        Transaction.Current is { } ambient &&
        participants.TryGetValue(ambient.TransactionInformation.LocalIdentifier, out var entry) &&
        entry.IsValueCreated ? entry.Value.Transaction.Id : null;

    /// <summary>Configure once per resource and share the data source with application code.</summary>
    public DbDataSource CreateDataSource(string resource)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(resource);
        return new ScopeDataSource(this, resource);
    }

    private sealed class ScopeDataSource(TransactionScopeAdapter adapter, string resource) : DbDataSource
    {
        public override string ConnectionString => string.Empty;
        protected override DbConnection CreateDbConnection() => new ScopeConnection(adapter, resource);
    }

    public DbConnection OpenConnection(string resource)
    {
        var connection = new ScopeConnection(this, resource);
        connection.Open();
        return connection;
    }

    public Task ExecuteRemoteAsync<T>(string resource, T work, CancellationToken cancellationToken = default) =>
        JoinCurrent().Owner.ExecuteRemoteAsync(resource, work, cancellationToken);

    internal (string AmbientId, ManagedTransaction Owner) JoinCurrent()
    {
        var ambient = Transaction.Current ?? throw new InvalidOperationException("Open the connection inside a TransactionScope.");
        if (TransactionContext.Current is not null)
            throw new InvalidOperationException("An independently managed transaction is already active.");
        string key = ambient.TransactionInformation.LocalIdentifier;
        var entry = participants.GetOrAdd(key, _ => new Lazy<Participant>(() => Enlist(ambient, key)));
        Participant participant;
        try { participant = entry.Value; }
        catch { participants.TryRemove(new KeyValuePair<string, Lazy<Participant>>(key, entry)); throw; }
        // Status is temporarily unavailable while the runtime is initializing its PSPE.
        // Wait for the shared enlistment to finish before asking the runtime for status.
        if (ambient.TransactionInformation.Status != System.Transactions.TransactionStatus.Active)
            throw new TransactionException("The ambient transaction is no longer active.");
        return (key, participant.Transaction);
    }

    // XA Start and cookie propagation in the existing provider are synchronous.
    public ValueTask<DbConnection> OpenConnectionAsync(string resource, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(OpenConnection(resource));
    }

    private Participant Enlist(Transaction ambient, string key)
    {
        var isolation = ambient.IsolationLevel switch
        {
            IsolationLevel.Serializable => System.Data.IsolationLevel.Serializable,
            IsolationLevel.ReadCommitted => System.Data.IsolationLevel.ReadCommitted,
            _ => throw new NotSupportedException($"Unsupported scope isolation: {ambient.IsolationLevel}.")
        };
        var participant = new Participant(coordinator, branchTimeout, isolation, () => participants.TryRemove(key, out _));
        if (!ambient.EnlistPromotableSinglePhase(participant, Participant.PromoterType))
        {
            var error = new TransactionException("This scope already has a durable transaction owner.");
            ambient.Rollback(error);
            throw error;
        }
        return participant;
    }

    private sealed class Participant(TransactionCoordinator owner, TimeSpan timeout, System.Data.IsolationLevel isolation,
        Action forget) : IPromotableSinglePhaseNotification
    {
        internal static readonly Guid PromoterType = new("724526cd-ffd5-4f54-9c81-1016d28becc6");
        internal ManagedTransaction Transaction { get; private set; } = null!;

        // The runtime grants the single-phase slot before invoking Initialize.
        public void Initialize() => Transaction = owner.BeginTransaction(timeout, isolation);
        public byte[] Promote() => throw new NotSupportedException("External transaction promotion is unsupported by this coordinator.");
        public void SinglePhaseCommit(SinglePhaseEnlistment enlistment) => Finish(enlistment, commit: true);
        public void Rollback(SinglePhaseEnlistment enlistment) => Finish(enlistment, commit: false);

        private void Finish(SinglePhaseEnlistment enlistment, bool commit)
        {
            Decision? decision;
            Exception? failure = null;
            try
            {
                if (commit) Transaction.Commit();
                else Transaction.Dispose(); // Active leases defer physical cleanup and veto any further work.
                decision = commit ? Decision.Commit : Decision.Rollback;
            }
            catch (Exception ex)
            {
                failure = ex;
                decision = null;
                try
                {
                    // An attempted decision write retires the transaction. Dispose can only request
                    // rollback if completion was refused before prepare (e.g. an outstanding lease).
                    Transaction.Dispose();
                    decision = owner.GetStatus(Transaction.Id).Decision;
                    if (decision is null && ex is not RecoveryRequiredException) decision = Decision.Rollback;
                }
                catch (Exception diagnostic) { failure = new AggregateException(ex, diagnostic); }
            }
            finally { forget(); }

            // A missed phase-two acknowledgement cannot reverse a durable commit. The existing
            // recovery service owns outstanding deliveries. An unreadable decision stays in doubt.
            switch (decision)
            {
                case Decision.Commit: enlistment.Committed(); break;
                case Decision.Rollback: enlistment.Aborted(failure); break;
                default: enlistment.InDoubt(failure); break;
            }
        }
    }
}
