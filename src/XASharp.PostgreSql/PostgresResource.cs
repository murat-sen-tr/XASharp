using System.Data.Common;
using Npgsql;

namespace XASharp.PostgreSql;

public sealed class PostgresResource : IIsolatedTransactionResource, ILastResource
{
    private readonly string connectionString;
    public string Key { get; }
    public string RecoveryIdentity { get; }

    public PostgresResource(string key, string connectionString)
    {
        Key = key;
        var settings = new NpgsqlConnectionStringBuilder(connectionString) { Enlist = false, Pooling = false, Multiplexing = false };
        ArgumentException.ThrowIfNullOrWhiteSpace(settings.Database);
        this.connectionString = settings.ConnectionString;
        RecoveryIdentity = "postgres:" + new NpgsqlConnectionStringBuilder { Host = settings.Host, Port = settings.Port, Database = settings.Database }.ConnectionString;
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
        using var connection = new NpgsqlConnection(connectionString);
        connection.Open();
        Execute(connection, "SET lock_timeout = '2s'");
        try
        {
            string verb = decision == Decision.Commit ? "COMMIT" : "ROLLBACK";
            Execute(connection, $"{verb} PREPARED {Gid(id)}");
            return;
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UndefinedObject)
        {
            // A missing GID alone says nothing about the outcome.
        }

        // A rollback marker also fences a late Start. Unique-key conflicts wait for an in-flight
        // insert or prepare, subject to lock_timeout. Never mark a missing commit as successful.
        if (decision == Decision.Rollback) Mark(connection, id, committed: false);
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT committed FROM public.xa_branch_outcome WHERE branch_id=$1 AND global_id=$2";
        cmd.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = id.Qualifier });
        cmd.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = id.GlobalId });
        if (cmd.ExecuteScalar() is not bool committed || committed != (decision == Decision.Commit))
            throw new InvalidOperationException($"Cannot confirm {decision} for PostgreSQL branch {id}.");
    }

    public void Attach(BranchId id, DbConnection connection, DbTransaction transaction) => throw new NotImplementedException();
    public void Commit(BranchId id, DbConnection connection, DbTransaction transaction) => throw new NotImplementedException();
    public Decision Confirm(BranchId id) => throw new NotImplementedException();

    private static void Mark(NpgsqlConnection connection, BranchId id, bool committed)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "INSERT INTO public.xa_branch_outcome (branch_id,global_id,committed) VALUES ($1,$2,$3)";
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
