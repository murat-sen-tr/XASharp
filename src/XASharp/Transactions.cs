using System.Data.Common;

namespace XASharp;

public readonly record struct BranchId(Guid GlobalId, Guid Qualifier);
public enum Decision { Rollback = 1, Commit = 2 }
public enum PrepareVote { Prepared, ReadOnly }

/// <summary>A stable key identifies one logical resource and database across coordinator restarts.</summary>
public interface IRecoverableResource
{
    string Key { get; }
    string RecoveryIdentity { get; }
    // Return only after confirming this exact decision, including on repeat delivery.
    void Resolve(BranchId id, Decision decision);
}

public interface ITransactionResource : IRecoverableResource
{
    ITransactionBranch Start(BranchId id, TimeSpan remaining);
}

/// <summary>One business request per resource and global transaction. Return only after durable prepare.</summary>
public interface IRemoteTransactionResource<in T> : IRecoverableResource
{
    Task PrepareAsync(BranchId branch, DateTimeOffset deadline, System.Data.IsolationLevel isolation,
        T work, CancellationToken cancellationToken);
}

/// <summary>Ordered work requests share one branch. Prepare must confirm every acknowledged operation.</summary>
public interface IMultiRequestTransactionResource<in T> : IRecoverableResource
{
    Task ExecuteAsync(BranchId branch, int sequence, DateTimeOffset deadline, System.Data.IsolationLevel isolation,
        T work, CancellationToken cancellationToken);
    void Prepare(BranchId branch, int lastSequence);
}

public interface ITransactionBranch : IDisposable
{
    DbConnection Connection { get; }
    PrepareVote Prepare();
    // End the live association before rollback delivery. Prepared branches survive Dispose.
    void EndForRollback();
}

public interface IIsolatedTransactionResource : ITransactionResource
{
    ITransactionBranch Start(BranchId id, TimeSpan remaining, System.Data.IsolationLevel isolation);
}

public sealed record ParticipantStatus(string Resource, string RecoveryIdentity, BranchId Branch, bool Acknowledged);
public sealed record TransactionStatus(Guid Id, DateTimeOffset Deadline, Decision? Decision, IReadOnlyList<ParticipantStatus> Participants)
{
    public bool Complete => Decision.HasValue && Participants.All(p => p.Acknowledged);
}

public sealed record RecoveryResult(TransactionStatus Status, IReadOnlyList<string> Errors);

public sealed class RecoveryRequiredException(Guid transactionId, Exception cause)
    : Exception($"Transaction {transactionId} needs recovery. Consult its durable journal before taking further action.", cause)
{
    public Guid TransactionId { get; } = transactionId;
}

public static class TransactionContext
{
    private static readonly AsyncLocal<Scope?> Ambient = new();
    public static ManagedTransaction? Current => Ambient.Value?.Owner;

    internal static IDisposable Enter(ManagedTransaction owner)
    {
        if (Current is { } previous && previous != owner)
            throw new InvalidOperationException("A different transaction is already ambient.");
        var scope = new Scope(owner, Ambient.Value);
        Ambient.Value = scope;
        return scope;
    }

    private sealed class Scope(ManagedTransaction owner, Scope? parent) : IDisposable
    {
        internal ManagedTransaction Owner { get; } = owner;
        public void Dispose()
        {
            if (Ambient.Value == this) Ambient.Value = parent;
            else if (Ambient.Value != parent) throw new InvalidOperationException("Dispose ambient scopes in reverse order.");
        }
    }
}

public sealed class ConnectionLease : IDisposable
{
    private Action? release;
    private readonly DbConnection connection;
    internal ConnectionLease(DbConnection connection, Action release) => (this.connection, this.release) = (connection, release);

    /// <summary>Borrowed open connection. Dispose readers and commands, then release the lease.</summary>
    public DbConnection Connection => release is not null ? connection : throw new ObjectDisposedException(nameof(ConnectionLease));
    public void Dispose() => Interlocked.Exchange(ref release, null)?.Invoke();
}
