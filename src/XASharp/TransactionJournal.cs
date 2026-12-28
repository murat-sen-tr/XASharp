using Microsoft.Data.Sqlite;

namespace XASharp;

// One local SQLite database is one coordinator lineage. Exclusive locking is held until Close or process death.
internal sealed class TransactionJournal : IDisposable
{
    private readonly object gate = new();
    private readonly SqliteConnection db;
    private readonly FileStream ownership;

    internal TransactionJournal(string path, bool createIfMissing)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        string fullPath = Path.GetFullPath(path);
        if (createIfMissing) Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        db = new(new SqliteConnectionStringBuilder
        {
            DataSource = fullPath, Pooling = false, Cache = SqliteCacheMode.Private, ForeignKeys = true, DefaultTimeout = 1,
            Mode = createIfMissing ? SqliteOpenMode.ReadWriteCreate : SqliteOpenMode.ReadWrite
        }.ToString());
        // An OS-held handle fences recovery even before SQLite has started a write transaction.
        // Leave the empty file in place: unlinking it while another process opens it would split ownership.
        ownership = new FileStream(fullPath + ".owner", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try
        {
            db.Open();
            Execute("""
                PRAGMA locking_mode=EXCLUSIVE;
                PRAGMA journal_mode=DELETE;
                PRAGMA synchronous=EXTRA;
                PRAGMA fullfsync=ON;
                """);
            UpgradeParticipants();
            UpgradeTransactions();
            if (createIfMissing) Execute("""
                BEGIN EXCLUSIVE;
                CREATE TABLE IF NOT EXISTS transactions (
                    id TEXT PRIMARY KEY NOT NULL, deadline INTEGER NOT NULL, decision INTEGER CHECK (decision IN (1, 2)), completed INTEGER
                );
                CREATE TABLE IF NOT EXISTS participants (
                    tx TEXT NOT NULL REFERENCES transactions(id), resource TEXT NOT NULL, identity TEXT NOT NULL, branch TEXT NOT NULL UNIQUE,
                    acknowledged INTEGER NOT NULL DEFAULT 0 CHECK (acknowledged IN (0, 1)),
                    last_resource INTEGER NOT NULL DEFAULT 0 CHECK (last_resource IN (0, 1)), PRIMARY KEY (tx, resource)
                );
                COMMIT;
                """);
            else Execute("SELECT t.id,t.deadline,t.decision,t.completed,p.tx,p.resource,p.identity,p.branch,p.acknowledged,p.last_resource FROM transactions t, participants p LIMIT 0");
        }
        catch { try { db.Dispose(); } finally { ownership.Dispose(); } throw; }
    }

    // Journals written before last resources existed lack the column. A single ALTER is atomic, and the older
    // columns stay untouched. A file without the table is left to creation or to the validation query.
    private void UpgradeParticipants()
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT count(*) > 0 AND NOT max(name='last_resource') FROM pragma_table_info('participants')";
        if (cmd.ExecuteScalar() is 1L)
            Execute("ALTER TABLE participants ADD COLUMN last_resource INTEGER NOT NULL DEFAULT 0 CHECK (last_resource IN (0, 1))");
    }

    // Journals written before purging existed lack the completion time. Their finished transactions get one when a purge first sees them.
    private void UpgradeTransactions()
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT count(*) > 0 AND NOT max(name='completed') FROM pragma_table_info('transactions')";
        if (cmd.ExecuteScalar() is 1L) Execute("ALTER TABLE transactions ADD COLUMN completed INTEGER");
    }

    private const string Finished = "decision IS NOT NULL AND NOT EXISTS (SELECT 1 FROM participants p WHERE p.tx=transactions.id AND p.acknowledged=0)";

    // Completion is recorded when a purge first observes it, which is never earlier than the real completion.
    internal void StampCompleted(DateTimeOffset now) =>
        Execute($"UPDATE transactions SET completed=$now WHERE completed IS NULL AND {Finished}", ("$now", now.ToUnixTimeMilliseconds()));

    internal List<Guid> Expired(DateTimeOffset cutoff)
    {
        lock (gate)
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = $"SELECT id FROM transactions WHERE completed <= $cutoff AND deadline <= $cutoff AND {Finished} ORDER BY rowid";
            cmd.Parameters.AddWithValue("$cutoff", cutoff.ToUnixTimeMilliseconds());
            using var reader = cmd.ExecuteReader();
            var ids = new List<Guid>();
            while (reader.Read()) ids.Add(Guid.Parse(reader.GetString(0)));
            return ids;
        }
    }

    // Deletes a finished transaction together with its participants. Anything else stays, whatever the caller asked.
    internal bool Forget(Guid id)
    {
        lock (gate)
        {
            using var transaction = db.BeginTransaction();
            using var cmd = db.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = $"""
                DELETE FROM participants WHERE tx=$id AND EXISTS (SELECT 1 FROM transactions WHERE id=$id AND {Finished});
                DELETE FROM transactions WHERE id=$id AND decision IS NOT NULL AND NOT EXISTS (SELECT 1 FROM participants p WHERE p.tx=$id);
                SELECT changes();
                """;
            cmd.Parameters.AddWithValue("$id", id.ToString("N"));
            bool deleted = cmd.ExecuteScalar() is 1L;
            transaction.Commit();
            return deleted;
        }
    }

    internal void Begin(Guid id, DateTimeOffset deadline)
    {
        if (Execute("INSERT INTO transactions(id,deadline) VALUES ($id,$deadline) ON CONFLICT(id) DO NOTHING",
            ("$id", id.ToString("N")), ("$deadline", deadline.ToUnixTimeMilliseconds())) != 1)
            throw new InvalidOperationException($"Transaction {id} already exists in this journal.");
    }

    internal void Enlist(IRecoverableResource resource, BranchId branch, bool lastResource = false) =>
        Execute("INSERT INTO participants(tx,resource,identity,branch,last_resource) VALUES ($id,$resource,$identity,$branch,$last)",
            ("$id", branch.GlobalId.ToString("N")), ("$resource", resource.Key), ("$identity", resource.RecoveryIdentity),
            ("$branch", branch.Qualifier.ToString("N")), ("$last", lastResource));

    internal void Decide(Guid id, Decision decision)
    {
        if (Execute("UPDATE transactions SET decision=$decision WHERE id=$id AND (decision IS NULL OR decision=$decision)",
            ("$decision", (int)decision), ("$id", id.ToString("N"))) != 1)
            throw new InvalidOperationException($"Conflicting or missing durable decision for {id}.");
    }

    internal void Acknowledge(BranchId branch)
    {
        if (Execute("UPDATE participants SET acknowledged=1 WHERE tx=$id AND branch=$branch",
            ("$id", branch.GlobalId.ToString("N")), ("$branch", branch.Qualifier.ToString("N"))) != 1)
            throw new InvalidOperationException($"Missing participant {branch}.");
    }

    internal List<Guid> Pending()
    {
        lock (gate)
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = """
                SELECT id FROM transactions t WHERE decision IS NULL OR EXISTS
                    (SELECT 1 FROM participants p WHERE p.tx=t.id AND p.acknowledged=0) ORDER BY t.rowid
                """;
            using var reader = cmd.ExecuteReader();
            var ids = new List<Guid>();
            while (reader.Read()) ids.Add(Guid.Parse(reader.GetString(0)));
            return ids;
        }
    }

    internal TransactionStatus Read(Guid id)
    {
        lock (gate)
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = """
                SELECT t.deadline,t.decision,p.resource,p.branch,p.acknowledged,p.identity,p.last_resource
                FROM transactions t LEFT JOIN participants p ON p.tx=t.id WHERE t.id=$id ORDER BY p.rowid
                """;
            cmd.Parameters.AddWithValue("$id", id.ToString("N"));
            using var reader = cmd.ExecuteReader();
            if (!reader.Read()) throw new KeyNotFoundException($"Unknown transaction {id}.");
            var deadline = DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(0));
            Decision? decision = reader.IsDBNull(1) ? null : (Decision)reader.GetInt32(1);
            var participants = new List<ParticipantStatus>();
            do
            {
                if (!reader.IsDBNull(2))
                    participants.Add(new(reader.GetString(2), reader.GetString(5), new(id, Guid.Parse(reader.GetString(3))), reader.GetBoolean(4))
                        { LastResource = reader.GetBoolean(6) });
            } while (reader.Read());
            return new(id, deadline, decision, participants);
        }
    }

    private int Execute(string sql, params (string Name, object Value)[] parameters)
    {
        lock (gate)
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = sql;
            foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value);
            return cmd.ExecuteNonQuery();
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            try { db.Dispose(); }
            finally { ownership.Dispose(); }
        }
    }
}
