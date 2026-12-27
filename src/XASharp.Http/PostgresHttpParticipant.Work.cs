using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using Npgsql;
using XASharp.PostgreSql;

namespace XASharp.Http;

public sealed partial class PostgresHttpParticipant
{
    private sealed class WorkSession(ITransactionBranch branch, DateTimeOffset deadline, IsolationLevel isolation)
    {
        public ITransactionBranch Branch { get; } = branch;
        public DateTimeOffset Deadline { get; } = deadline;
        public IsolationLevel Isolation { get; } = isolation;
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public Timer? Expiry { get; set; }
        public int Sequence { get; set; }
        public byte[]? Hash { get; set; }
        public BusinessReply? Receipt { get; set; }
    }

    private readonly ConcurrentDictionary<BranchId, WorkSession> sessions = new();

    internal async Task<BusinessReply> ExecuteWorkAsync(BranchId id, int sequence, DateTimeOffset deadline, IsolationLevel isolation,
        byte[] hash, Func<DbConnection, Task<BusinessReply>> execute, CancellationToken ct)
    {
        if (sequence < 1 || id.GlobalId == Guid.Empty || id.Qualifier == Guid.Empty ||
            isolation is not (IsolationLevel.ReadCommitted or IsolationLevel.Serializable)) return new(400);
        using var db = await LockAsync(id, ct);
        var remaining = deadline - DateTimeOffset.UtcNow;
        if (remaining <= TimeSpan.Zero || remaining.TotalMilliseconds > uint.MaxValue - 1) return new(409);
        if (!sessions.TryGetValue(id, out var session))
        {
            // An existing registration without its live session can never restart from operation one.
            if (sequence != 1 || !await RegisterAsync(db, id, hash, ct)) return new(409);
            session = new WorkSession(pg.Start(id, remaining, isolation), deadline, isolation);
            sessions[id] = session;
            session.Expiry = new Timer(_ => ExpireSession(id, session), null, Timeout.Infinite, Timeout.Infinite);
            var due = deadline - DateTimeOffset.UtcNow;
            session.Expiry.Change(due > TimeSpan.Zero ? due : TimeSpan.Zero, TimeSpan.FromSeconds(1));
        }
        await session.Gate.WaitAsync(ct);
        try
        {
            if (!sessions.ContainsKey(id) || session.Deadline != deadline || session.Isolation != isolation) return new(409);
            if (sequence == session.Sequence)
                return hash.AsSpan().SequenceEqual(session.Hash) ? session.Receipt! : new(409);
            if (sequence - 1 != session.Sequence) return new(409);
            var reply = await execute(session.Branch.Connection);
            if (!reply.Successful || deadline <= DateTimeOffset.UtcNow)
            {
                CloseSession(id, session);
                return reply.Successful ? new(409) : reply;
            }
            session.Sequence = sequence;
            session.Hash = hash;
            session.Receipt = reply;
            return reply;
        }
        catch
        {
            CloseSession(id, session);
            throw;
        }
        finally { session.Gate.Release(); }
    }

    internal async Task<bool> VoteAsync(BranchId id, int lastSequence, CancellationToken ct)
    {
        if (lastSequence <= 0 || id.GlobalId == Guid.Empty || id.Qualifier == Guid.Empty) return false;
        using var db = await LockAsync(id, ct);
        if (!sessions.TryGetValue(id, out var session))
        {
            using var replay = new NpgsqlCommand($"""
                SELECT EXISTS (SELECT FROM {tables.QuotedRequest} r JOIN pg_prepared_xacts p ON p.gid=$4
                    WHERE r.branch_id=$1 AND r.global_id=$2 AND r.prepared_through=$3 AND p.database=current_database())
                """, db);
            replay.Parameters.AddWithValue(id.Qualifier);
            replay.Parameters.AddWithValue(id.GlobalId);
            replay.Parameters.AddWithValue(lastSequence);
            replay.Parameters.AddWithValue(PostgresResource.PreparedTransactionId(id));
            return await replay.ExecuteScalarAsync(ct) is true;
        }
        await session.Gate.WaitAsync(ct);
        bool preparing = false;
        try
        {
            if (!sessions.ContainsKey(id) || session.Sequence != lastSequence || session.Deadline <= DateTimeOffset.UtcNow) return false;
            preparing = true;
            using var mark = new NpgsqlCommand($"""
                UPDATE {tables.QuotedRequest} SET prepared_through=$3 WHERE branch_id=$1 AND global_id=$2
                """, db);
            mark.Parameters.AddWithValue(id.Qualifier);
            mark.Parameters.AddWithValue(id.GlobalId);
            mark.Parameters.AddWithValue(lastSequence);
            if (await mark.ExecuteNonQueryAsync(ct) != 1) throw new InvalidDataException("Missing HTTP branch registration.");
            return session.Branch.Prepare() == PrepareVote.Prepared;
        }
        finally
        {
            try { if (preparing) CloseSession(id, session); }
            finally { session.Gate.Release(); }
        }
    }

    private void ExpireSession(BranchId id, WorkSession session)
    {
        // An endpoint can still be unwinding. Its connection must remain valid until it releases the gate.
        if (!session.Gate.Wait(0)) return;
        try { CloseSession(id, session); }
        finally { session.Gate.Release(); }
    }

    private void CloseSession(BranchId id, WorkSession session)
    {
        if (!sessions.TryRemove(new KeyValuePair<BranchId, WorkSession>(id, session))) return;
        session.Expiry?.Dispose();
        session.Branch.Dispose();
    }
}
