using System.Data.Common;
using Npgsql;

namespace XASharp.PostgreSql;

public sealed class PostgresResource : IIsolatedTransactionResource, ILastResource, IForgettableResource
{
    private readonly string connectionString;
    private readonly string database;
    private readonly string outcomeTable;
    public const string DefaultOutcomeTable = "public.xa_branch_outcome";
    public string Key { get; }
    public string RecoveryIdentity { get; }

    public PostgresResource(string key, string connectionString) : this(key, connectionString, DefaultOutcomeTable) { }

    public PostgresResource(string key, string connectionString, string outcomeTable)
    {
        this.outcomeTable = TableName.Quote(outcomeTable, '"', '"');
        Key = key;
        var settings = new NpgsqlConnectionStringBuilder(connectionString) { Enlist = false, Pooling = false, Multiplexing = false };
        ArgumentException.ThrowIfNullOrWhiteSpace(settings.Database);
        database = settings.Database;
        this.connectionString = settings.ConnectionString;
        RecoveryIdentity = "postgres:" + new NpgsqlConnectionStringBuilder { Host = settings.Host, Port = settings.Port, Database = settings.Database }.ConnectionString;
        // Recovery under another name would read an empty table and could take committed work for missing work.
        if (outcomeTable != DefaultOutcomeTable) RecoveryIdentity += ";outcome=" + outcomeTable;
    }

    // Only internally generated hex digits enter PostgreSQL's required string literal.
    public static string PreparedTransactionId(BranchId id) => $"sqlxa_{id.GlobalId:N}_{id.Qualifier:N}";
    private static string Gid(BranchId id) => $"'{PreparedTransactionId(id)}'";

    public ITransactionBranch Start(BranchId id, TimeSpan remaining) => Start(id, remaining, System.Data.IsolationLevel.Unspecified);

    public ITransactionBranch Start(BranchId id, TimeSpan remaining, System.Data.IsolationLevel isolation)
    {
        if (remaining <= TimeSpan.Zero) throw new TimeoutException();
        var connection = new NpgsqlConnection(connectionString);
        try
        {
            connection.Open();
            Execute(connection, isolation switch
            {
                System.Data.IsolationLevel.Unspecified => "BEGIN",
                System.Data.IsolationLevel.ReadCommitted => "BEGIN ISOLATION LEVEL READ COMMITTED",
                System.Data.IsolationLevel.Serializable => "BEGIN ISOLATION LEVEL SERIALIZABLE",
                _ => throw new NotSupportedException($"Unsupported scope isolation: {isolation}.")
            });
            Mark(connection, id, committed: true);
            return new Branch(connection, id);
        }
        catch { connection.Dispose(); throw; }
    }

    public void Resolve(BranchId id, Decision decision)
    {
        if (decision is not (Decision.Commit or Decision.Rollback)) throw new ArgumentOutOfRangeException(nameof(decision));
        using var connection = OpenForOutcome();
        try
        {
            string verb = decision == Decision.Commit ? "COMMIT" : "ROLLBACK";
            Execute(connection, $"{verb} PREPARED {Gid(id)}");
            if (decision == Decision.Commit) return;
            // The branch took its marker with it. Without a reservation, a delayed duplicate could prepare the branch again.
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UndefinedObject)
        {
            // A missing GID alone says nothing about the outcome.
        }

        // A rollback marker also fences a late Start. Unique-key conflicts wait for an in-flight
        // insert or prepare, subject to lock_timeout. Never mark a missing commit as successful.
        var actual = decision == Decision.Rollback ? ReserveRollback(connection, id) : ReadOutcome(connection, id);
        if (actual != decision)
            throw new InvalidOperationException($"Cannot confirm {decision} for PostgreSQL branch {id}.");
    }

    public void Attach(BranchId id, DbConnection connection, DbTransaction transaction)
    {
        if (connection.Database != database)
            throw new ArgumentException($"The connection uses database '{connection.Database}' instead of '{database}'.", nameof(connection));
        Mark((NpgsqlConnection)connection, id, committed: true);
    }

    public void Commit(BranchId id, DbConnection connection, DbTransaction transaction)
    {
        // COMMIT on an aborted transaction rolls back without an error, so prove first that the marker is still part of
        // a live one. An asynchronous commit could be lost after the other participants commit.
        using (var check = connection.CreateCommand())
        {
            check.CommandText = $"""
                SELECT committed, CASE current_setting('synchronous_commit') WHEN 'off' THEN set_config('synchronous_commit', 'on', true) END
                FROM {outcomeTable} WHERE branch_id=$1 AND global_id=$2
                """;
            check.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = id.Qualifier });
            check.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = id.GlobalId });
            if (check.ExecuteScalar() is not true)
                throw new InvalidOperationException($"The local transaction no longer carries the marker for PostgreSQL branch {id}.");
        }
        transaction.Commit();
    }

    public void Forget(BranchId id)
    {
        using var connection = OpenForOutcome();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = $"DELETE FROM {outcomeTable} WHERE branch_id=$1 AND global_id=$2";
        cmd.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = id.Qualifier });
        cmd.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = id.GlobalId });
        cmd.ExecuteNonQuery();
    }

    public Decision Confirm(BranchId id)
    {
        using var connection = OpenForOutcome();
        return ReserveRollback(connection, id);
    }

    // The insert waits for an in-flight marker, subject to lock_timeout. It either finds a committed marker or
    // leaves a rollback marker behind that refuses a late one.
    private Decision ReserveRollback(NpgsqlConnection connection, BranchId id)
    {
        Mark(connection, id, committed: false);
        return ReadOutcome(connection, id) ?? throw new InvalidOperationException($"PostgreSQL branch {id} has no readable outcome.");
    }

    private NpgsqlConnection OpenForOutcome()
    {
        var connection = new NpgsqlConnection(connectionString);
        try
        {
            connection.Open();
            // A rollback reservation must survive a server crash before anyone acts on it.
            Execute(connection, "SELECT set_config('lock_timeout', '2s', false), CASE current_setting('synchronous_commit') WHEN 'off' THEN set_config('synchronous_commit', 'on', false) END");
            return connection;
        }
        catch { connection.Dispose(); throw; }
    }

    private Decision? ReadOutcome(NpgsqlConnection connection, BranchId id)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = $"SELECT committed FROM {outcomeTable} WHERE branch_id=$1 AND global_id=$2";
        cmd.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = id.Qualifier });
        cmd.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = id.GlobalId });
        return cmd.ExecuteScalar() is bool committed ? committed ? Decision.Commit : Decision.Rollback : null;
    }

    private void Mark(NpgsqlConnection connection, BranchId id, bool committed)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = $"INSERT INTO {outcomeTable} (branch_id,global_id,committed) VALUES ($1,$2,$3)";
        if (!committed) cmd.CommandText += " ON CONFLICT (branch_id) DO NOTHING";
        cmd.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = id.Qualifier });
        cmd.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = id.GlobalId });
        cmd.Parameters.Add(new NpgsqlParameter<bool> { TypedValue = committed });
        cmd.ExecuteNonQuery();
    }

    private static void Execute(NpgsqlConnection connection, string sql)
    {
        using var cmd = new NpgsqlCommand(sql, connection);
        cmd.ExecuteNonQuery();
    }

    private sealed class Branch(NpgsqlConnection connection, BranchId id) : ITransactionBranch
    {
        private bool prepared;
        public DbConnection Connection => connection;
        public PrepareVote Prepare()
        {
            Execute(connection, $"PREPARE TRANSACTION {Gid(id)}");
            // PostgreSQL can finish an already-aborted transaction with a rollback command tag.
            // A successful round trip alone is insufficient evidence of a prepare vote.
            using var verify = connection.CreateCommand();
            verify.CommandText = $"SELECT EXISTS (SELECT FROM pg_prepared_xacts WHERE gid={Gid(id)} AND database=current_database())";
            if (verify.ExecuteScalar() is not true)
                throw new InvalidOperationException($"PostgreSQL did not retain prepared branch {id}.");
            prepared = true;
            return PrepareVote.Prepared;
        }
        public void EndForRollback()
        {
            if (!prepared && connection.State == System.Data.ConnectionState.Open) Execute(connection, "ROLLBACK");
        }
        public void Dispose() => connection.Dispose();
    }
}
