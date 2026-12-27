using System.Data;
using System.Data.Common;
using Microsoft.Data.Sqlite;
using XASharp;
using Xunit;

namespace XASharp.Tests;

[Trait("Subject", "TransactionCoordinator")]
public sealed class LastResourceTests : IDisposable
{
    private readonly string directory = Directory.CreateTempSubdirectory("sqlxa-last-").FullName;
    private string Journal => Path.Combine(directory, "journal.db");
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(1);
    public void Dispose() => Directory.Delete(directory, recursive: true);

    [Fact]
    public void SuppliedIdentityIsJournaledAndReachesTheBranch()
    {
        var id = Guid.NewGuid();
        var branch = new FakeBranchResource("branch");
        using var owner = new TransactionCoordinator(Journal, [branch]);
        using (var tx = owner.Begin(id, Timeout, IsolationLevel.ReadCommitted))
        {
            Assert.Equal(id, tx.Id);
            tx.Rent("branch").Dispose();
            tx.Commit();
        }
        Assert.Equal(id, Assert.Single(branch.Started).GlobalId);
        Assert.Equal(IsolationLevel.ReadCommitted, branch.Isolation);
        Assert.Equal(id, Assert.Single(owner.GetStatus(id).Participants).Branch.GlobalId);
    }

    [Fact]
    public void ReusedOrEmptyIdentityIsRejected()
    {
        var id = Guid.NewGuid();
        using var owner = new TransactionCoordinator(Journal, Array.Empty<IRecoverableResource>());
        using (var tx = owner.Begin(id, Timeout, IsolationLevel.ReadCommitted)) tx.Commit();
        Assert.Throws<InvalidOperationException>(() => owner.Begin(id, Timeout, IsolationLevel.ReadCommitted));
        Assert.Throws<ArgumentException>(() => owner.Begin(Guid.Empty, Timeout, IsolationLevel.ReadCommitted));
        Assert.Equal(Decision.Commit, owner.GetStatus(id).Decision);
        Assert.Empty(owner.RecoverPending());
    }

    [Fact]
    public void SuppliedIdentityStillRefusesAnAmbientTransactionScope()
    {
        using var owner = new TransactionCoordinator(Journal, Array.Empty<IRecoverableResource>());
        using var outer = new System.Transactions.TransactionScope();
        Assert.Throws<NotSupportedException>(() => owner.Begin(Guid.NewGuid(), Timeout, IsolationLevel.ReadCommitted));
    }

    // The exact schema and connection pragmas written by 0.1.0-preview.3.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void JournalWrittenByPreview3OpensAndCompletesItsPendingWork(bool createIfMissing)
    {
        Guid committed = Guid.NewGuid(), undecided = Guid.NewGuid();
        using (var db = new SqliteConnection($"Data Source={Journal};Pooling=False"))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = $"""
                CREATE TABLE transactions (
                    id TEXT PRIMARY KEY NOT NULL, deadline INTEGER NOT NULL, decision INTEGER CHECK (decision IN (1, 2))
                );
                CREATE TABLE participants (
                    tx TEXT NOT NULL REFERENCES transactions(id), resource TEXT NOT NULL, identity TEXT NOT NULL, branch TEXT NOT NULL UNIQUE,
                    acknowledged INTEGER NOT NULL DEFAULT 0 CHECK (acknowledged IN (0, 1)), PRIMARY KEY (tx, resource)
                );
                INSERT INTO transactions VALUES ('{committed:N}', 0, 2), ('{undecided:N}', 0, NULL);
                INSERT INTO participants VALUES ('{committed:N}', 'branch', 'branch', '{Guid.NewGuid():N}', 0),
                    ('{undecided:N}', 'branch', 'branch', '{Guid.NewGuid():N}', 0);
                """;
            cmd.ExecuteNonQuery();
        }
        for (int open = 0; open < 2; open++) // The second open must accept its own upgrade.
        {
            var branch = new FakeBranchResource("branch");
            using var owner = new TransactionCoordinator(Journal, [branch], createJournalIfMissing: createIfMissing);
            Assert.All(owner.GetStatus(committed).Participants, p => Assert.False(p.LastResource));
            Assert.Equal(open == 0 ? 2 : 0, owner.RecoverPending().Count);
            Assert.Equal(open == 0 ? [Decision.Commit, Decision.Rollback] : [], branch.Deliveries);
            Assert.True(owner.GetStatus(committed).Complete);
            Assert.Equal(Decision.Rollback, owner.GetStatus(undecided).Decision);
        }
    }

    private sealed class FakeBranchResource(string key) : IIsolatedTransactionResource
    {
        public string Key { get; } = key;
        public string RecoveryIdentity { get; init; } = key;
        public bool RejectPrepare;
        public bool Prepared;
        public IsolationLevel? Isolation;
        public List<BranchId> Started { get; } = [];
        public List<Decision> Deliveries { get; } = [];

        public ITransactionBranch Start(BranchId id, TimeSpan remaining) => throw new InvalidOperationException("Expected an isolation level.");
        public ITransactionBranch Start(BranchId id, TimeSpan remaining, IsolationLevel isolation)
        {
            Started.Add(id);
            Isolation = isolation;
            var db = new SqliteConnection("Data Source=:memory:");
            db.Open();
            return new Branch(this, db);
        }
        public void Resolve(BranchId id, Decision decision) => Deliveries.Add(decision);

        private sealed class Branch(FakeBranchResource owner, DbConnection connection) : ITransactionBranch
        {
            public DbConnection Connection => connection;
            public PrepareVote Prepare()
            {
                if (owner.RejectPrepare) throw new InvalidOperationException("Rejected prepare.");
                owner.Prepared = true;
                return PrepareVote.Prepared;
            }
            public void EndForRollback() { }
            public void Dispose() => connection.Dispose();
        }
    }
}
