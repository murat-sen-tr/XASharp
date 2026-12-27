using System.Data;
using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;
using Npgsql;
using XASharp.PostgreSql;
using XASharp.SystemTransactions;

namespace XASharp.Http;

internal sealed record BusinessReply(int Status, string? ContentType = null, byte[]? Body = null)
{
    internal bool Successful => Status is >= 200 and < 300;
    internal static readonly BusinessReply Empty = new(204);
}

/// <summary>One named PostgreSQL participant shared by the business route and phase-two endpoints.</summary>
public sealed partial class PostgresHttpParticipant
{
    private readonly PostgresResource pg;
    private readonly string controlConnection;
    private readonly byte[] secret;
    private readonly PostgresHttpTables tables;
    internal string Identity { get; }
    internal ImportedBranchDataSource Imported { get; } = new();
    public DbDataSource DataSource => Imported;

    public PostgresHttpParticipant(string identity, string connectionString, string token) : this(identity, connectionString, token, null) { }

    public PostgresHttpParticipant(string identity, string connectionString, string token, PostgresHttpTables? tables)
    {
        this.tables = tables ??= PostgresHttpTables.Default;
        ArgumentException.ThrowIfNullOrWhiteSpace(identity);
        ArgumentException.ThrowIfNullOrWhiteSpace(token);
        Identity = tables.Identify(identity);
        secret = SHA256.HashData(Encoding.UTF8.GetBytes($"Bearer {token}"));
        pg = new PostgresResource(identity, connectionString, tables.Outcome);
        controlConnection = new NpgsqlConnectionStringBuilder(connectionString)
            { Pooling = false, Enlist = false, Multiplexing = false }.ConnectionString;
    }

    internal int Authenticate(IHeaderDictionary headers)
    {
        var presented = SHA256.HashData(Encoding.UTF8.GetBytes(headers.Authorization.ToString()));
        if (!CryptographicOperations.FixedTimeEquals(secret, presented)) return 401;
        return headers[VoteHeaders.Participant] == Identity ? 200 : 409;
    }

    internal async Task<BusinessReply> PrepareAsync(BranchId id, DateTimeOffset deadline, IsolationLevel isolation,
        byte[] hash, bool cacheReply, Func<DbConnection, Task<BusinessReply>> execute, CancellationToken ct)
    {
        if (id.GlobalId == Guid.Empty || id.Qualifier == Guid.Empty ||
            isolation is not (IsolationLevel.Serializable or IsolationLevel.ReadCommitted)) return new(400);
        using var db = await LockAsync(id, ct);
        if (deadline <= DateTimeOffset.UtcNow) return new(409);
        await RegisterAsync(db, id, hash, ct);
        using var state = new NpgsqlCommand($"""
            SELECT r.global_id=$2 AND r.request_hash=$3,
                EXISTS(SELECT FROM {tables.QuotedOutcome} WHERE branch_id=$1),
                EXISTS(SELECT FROM pg_prepared_xacts WHERE gid=$4 AND database=current_database())
            FROM {tables.QuotedRequest} r WHERE r.branch_id=$1
            """, db);
        state.Parameters.AddWithValue(id.Qualifier);
        state.Parameters.AddWithValue(id.GlobalId);
        state.Parameters.AddWithValue(hash);
        state.Parameters.AddWithValue(PostgresResource.PreparedTransactionId(id));
        bool prepared;
        using (var row = await state.ExecuteReaderAsync(ct))
        {
            if (!await row.ReadAsync(ct) || !row.GetBoolean(0) || row.GetBoolean(1)) return new(409);
            prepared = row.GetBoolean(2);
        }
        if (prepared) return cacheReply ? await ReadReply(db, id, ct) : BusinessReply.Empty;

        using var local = pg.Start(id, deadline - DateTimeOffset.UtcNow, isolation);
        var reply = await execute(local.Connection);
        if (!reply.Successful) return reply; // Disposing the live session rolls back endpoint writes.
        if (cacheReply) await SaveReply(db, id, reply, ct);
        ct.ThrowIfCancellationRequested();
        if (deadline <= DateTimeOffset.UtcNow) return new(409);
        if (local.Prepare() != PrepareVote.Prepared) throw new InvalidOperationException("Expected a prepared PostgreSQL write.");
        return reply;
    }

    // Save under the branch lock before PREPARE. A cached reply counts only alongside the live GID.
    private async Task SaveReply(NpgsqlConnection db, BranchId id, BusinessReply reply, CancellationToken ct)
    {
        using var cmd = new NpgsqlCommand($"""
            INSERT INTO {tables.QuotedReply} (branch_id,status,content_type,body) VALUES ($1,$2,$3,$4)
            ON CONFLICT (branch_id) DO UPDATE SET status=EXCLUDED.status,content_type=EXCLUDED.content_type,body=EXCLUDED.body
            """, db);
        cmd.Parameters.AddWithValue(id.Qualifier);
        cmd.Parameters.AddWithValue(reply.Status);
        cmd.Parameters.AddWithValue(reply.ContentType ?? "");
        cmd.Parameters.AddWithValue(reply.Body ?? Array.Empty<byte>());
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private async Task<BusinessReply> ReadReply(NpgsqlConnection db, BranchId id, CancellationToken ct)
    {
        using var cmd = new NpgsqlCommand($"SELECT status,content_type,body FROM {tables.QuotedReply} WHERE branch_id=$1", db);
        cmd.Parameters.AddWithValue(id.Qualifier);
        using var row = await cmd.ExecuteReaderAsync(ct);
        if (!await row.ReadAsync(ct)) throw new InvalidDataException("Prepared branch is missing its business response.");
        return new(row.GetInt32(0), row.GetString(1), row.GetFieldValue<byte[]>(2));
    }

    internal async Task ResolveAsync(BranchId id, Decision decision, CancellationToken ct)
    {
        using var db = await LockAsync(id, ct);
        if (decision == Decision.Rollback && sessions.TryGetValue(id, out var session))
        {
            await session.Gate.WaitAsync(ct);
            try { CloseSession(id, session); }
            finally { session.Gate.Release(); }
        }
        pg.Resolve(id, decision);
    }

    private async Task<bool> RegisterAsync(NpgsqlConnection db, BranchId id, byte[] hash, CancellationToken ct)
    {
        using var register = new NpgsqlCommand($"""
            INSERT INTO {tables.QuotedRequest} (branch_id,global_id,request_hash)
            SELECT $1,$2,$3 WHERE NOT EXISTS (SELECT FROM {tables.QuotedOutcome} WHERE branch_id=$1)
            ON CONFLICT (branch_id) DO NOTHING
            """, db);
        register.Parameters.AddWithValue(id.Qualifier);
        register.Parameters.AddWithValue(id.GlobalId);
        register.Parameters.AddWithValue(hash);
        return await register.ExecuteNonQueryAsync(ct) == 1;
    }

    private async Task<NpgsqlConnection> LockAsync(BranchId id, CancellationToken ct)
    {
        var db = new NpgsqlConnection(controlConnection);
        try
        {
            await db.OpenAsync(ct);
            using var cmd = new NpgsqlCommand("SELECT pg_try_advisory_lock(hashtextextended($1, 0))", db);
            cmd.Parameters.AddWithValue(id.Qualifier.ToString("N"));
            if (await cmd.ExecuteScalarAsync(ct) is not true) throw new InvalidOperationException("Branch is busy. Retry delivery.");
            return db;
        }
        catch { await db.DisposeAsync(); throw; }
    }
}
