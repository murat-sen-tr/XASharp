using System.Data;
using System.Data.Common;
using Microsoft.Data.Sqlite;
using XASharp;
using Xunit;

namespace XASharp.Tests;

[Trait("Subject", "TransactionCoordinator")]
public sealed class PurgeTests : IDisposable
{
    private readonly string directory = Directory.CreateTempSubdirectory("sqlxa-purge-").FullName;
    private readonly Clock clock = new();
    private string Journal => Path.Combine(directory, "journal.db");
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(1), Retention = TimeSpan.FromDays(7), Later = TimeSpan.FromDays(8);
    public void Dispose() => Directory.Delete(directory, recursive: true);

    [Fact]
    public void OnlyCompleteTransactionsPastRetentionAreForgotten()
    {
        var (undecided, unacknowledged) = WritePending();
        var a = new Forgettable("a");
        using var owner = Open(a);
        Guid old = Commit(owner, "a"), slow = Commit(owner, TimeSpan.FromDays(30), "a"), empty = Commit(owner);
        var oldBranch = Assert.Single(owner.GetStatus(old).Participants).Branch;
        Assert.Empty(owner.PurgeCompleted(Retention));

        clock.Advance(Later);
        Guid fresh = Commit(owner, "a");
        using var active = owner.Begin(Timeout);
        active.Rent("a").Dispose();
        var purged = owner.PurgeCompleted(Retention);

        Assert.Equal(new[] { old, empty }.Order(), purged.Select(r => r.Status.Id).Order());
        Assert.All(purged, r => Assert.Empty(r.Errors));
        Assert.Equal([oldBranch], a.Forgotten);
        Assert.Throws<KeyNotFoundException>(() => owner.GetStatus(old));
        Assert.Throws<KeyNotFoundException>(() => owner.GetStatus(empty));
        Assert.True(owner.GetStatus(slow).Complete); // Its deadline is still within the retention period.
        Assert.True(owner.GetStatus(fresh).Complete);
        Assert.Null(owner.GetStatus(undecided).Decision);
        Assert.False(owner.GetStatus(unacknowledged).Complete);

        active.Commit();
        Assert.Empty(owner.PurgeCompleted(Retention));
        Assert.Equal(2, owner.RecoverPending().Count(r => r.Status.Complete));
    }

    [Fact]
    public void UnreachableTargetKeepsItsTransactionsWithoutStoppingOthers()
    {
        var a = new Forgettable("a") { Fail = true };
        var b = new Forgettable("b");
        using var owner = Open(a, b);
        Guid both = Commit(owner, "a", "b"), second = Commit(owner, "a"), other = Commit(owner, "b");
        Assert.Empty(owner.PurgeCompleted(Retention));
        clock.Advance(Later);

        var results = owner.PurgeCompleted(Retention);
        Assert.Contains(results, r => r.Status.Id == other && r.Errors.Count == 0);
        var failed = Assert.Single(results, r => r.Errors.Count > 0);
        Assert.Equal(both, failed.Status.Id);
        Assert.StartsWith("a: ", Assert.Single(failed.Errors));
        Assert.Equal(1, a.Attempts); // A target that failed once is not called again in the same round.
        Assert.True(owner.GetStatus(both).Complete);
        Assert.True(owner.GetStatus(second).Complete);
        Assert.Throws<KeyNotFoundException>(() => owner.GetStatus(other));

        a.Fail = false;
        var retried = owner.PurgeCompleted(Retention);
        Assert.Equal(new[] { both, second }.Order(), retried.Select(r => r.Status.Id).Order());
        Assert.All(retried, r => Assert.Empty(r.Errors));
        Assert.Throws<KeyNotFoundException>(() => owner.GetStatus(both));
        Assert.Empty(owner.PurgeCompleted(Retention));
    }

    [Fact]
    public void MissingOrChangedResourceIsReportedPerTransaction()
    {
        Guid id;
        using (var first = Open(new Forgettable("a"))) id = Commit(first, "a");
        using (var renamed = Open(new Forgettable("a") { RecoveryIdentity = "moved" }))
        {
            Assert.Empty(renamed.PurgeCompleted(Retention));
            clock.Advance(Later);
            Assert.NotEmpty(Assert.Single(renamed.PurgeCompleted(Retention)).Errors);
        }
        using (var missing = Open()) Assert.NotEmpty(Assert.Single(missing.PurgeCompleted(Retention)).Errors);
        using var restored = Open(new Forgettable("a"));
        Assert.Empty(Assert.Single(restored.PurgeCompleted(Retention)).Errors);
        Assert.Throws<KeyNotFoundException>(() => restored.GetStatus(id));
    }

    [Fact]
    public void RetentionOfAPendingTransactionStartsAfterItCompletes()
    {
        var (undecided, unacknowledged) = WritePending();
        using var owner = Open(new Forgettable("a"));
        Assert.Empty(owner.PurgeCompleted(Retention)); // Both are still pending.
        clock.Advance(Later);
        Assert.All(owner.RecoverPending(), r => Assert.True(r.Status.Complete));
        Assert.Empty(owner.PurgeCompleted(Retention));

        clock.Advance(Later);
        Assert.Equal(new[] { undecided, unacknowledged }.Order(), owner.PurgeCompleted(Retention).Select(r => r.Status.Id).Order());
    }

    // A database moved to another server leaves old transactions that no longer match. They must not hold back the new ones.
    [Fact]
    public void TransactionsOfAMovedResourceDoNotBlockItsNewOnes()
    {
        Guid old, older;
        using (var before = Open(new Forgettable("a") { RecoveryIdentity = "old" })) (older, old) = (Commit(before, "a"), Commit(before, "a"));
        var a = new Forgettable("a") { RecoveryIdentity = "new" };
        using var owner = Open(a);
        Guid current = Commit(owner, "a");
        Assert.Empty(owner.PurgeCompleted(Retention));
        clock.Advance(Later);

        var results = owner.PurgeCompleted(Retention, 2); // One report for the old identity leaves room under the limit.
        Assert.Equal([older, current], results.Select(r => r.Status.Id));
        Assert.NotEmpty(results[0].Errors);
        Assert.Empty(results[1].Errors);
        Assert.Equal(1, a.Attempts);
        Assert.True(owner.GetStatus(old).Complete);
    }

    [Fact]
    public void TransactionForgottenAtItsTargetsIsRemovedFromTheJournalNextRound()
    {
        var a = new Forgettable("a");
        var b = new Forgettable("b");
        using var owner = Open(a, b);
        Guid id = Commit(owner, "a", "b");
        // The previous round deleted the evidence at every target and died before it deleted the journal record.
        foreach (var participant in owner.GetStatus(id).Participants)
            (participant.Resource == "a" ? a : b).Forget(participant.Branch);
        Assert.Empty(owner.PurgeCompleted(Retention));
        clock.Advance(Later);

        Assert.Empty(Assert.Single(owner.PurgeCompleted(Retention)).Errors);
        Assert.Throws<KeyNotFoundException>(() => owner.GetStatus(id));
        Assert.Equal(4, a.Forgotten.Count + b.Forgotten.Count); // Once by the dead round and once again.
    }

    [Fact]
    public void LimitCountsOnlyTransactionsThatCanBeForgotten()
    {
        var a = new Forgettable("a");
        using var owner = Open(a, new Plain("plain"));
        Guid unsupported = Commit(owner, "plain");
        Guid[] ids = [Commit(owner, "a"), Commit(owner, "a"), Commit(owner, "a")];
        Assert.Empty(owner.PurgeCompleted(Retention));
        clock.Advance(Later);

        Assert.Equal(ids[..2], owner.PurgeCompleted(Retention, 2).Select(r => r.Status.Id));
        Assert.Equal(ids[2..], owner.PurgeCompleted(Retention, 2).Select(r => r.Status.Id));
        Assert.Empty(owner.PurgeCompleted(Retention));
        Assert.True(owner.GetStatus(unsupported).Complete);
    }

    [Fact]
    public void RejectsInvalidArguments()
    {
        using var owner = Open();
        Assert.Throws<ArgumentOutOfRangeException>(() => owner.PurgeCompleted(TimeSpan.Zero));
        Assert.Throws<ArgumentOutOfRangeException>(() => owner.PurgeCompleted(TimeSpan.FromDays(-1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => owner.PurgeCompleted(Retention, 0));
    }

    [Fact]
    public async Task CommitAndRecoveryProceedWhileATargetIsSlowToForget()
    {
        var (undecided, unacknowledged) = WritePending();
        using var release = new ManualResetEventSlim();
        using var entered = new SemaphoreSlim(0);
        var a = new Forgettable("a") { OnForget = () => { entered.Release(); release.Wait(TimeSpan.FromSeconds(30)); } };
        using var owner = Open(a, new Forgettable("b"));
        Commit(owner, "a");
        Assert.Empty(owner.PurgeCompleted(Retention));
        clock.Advance(Later);

        var purge = Task.Run(() => owner.PurgeCompleted(Retention));
        Assert.True(await entered.WaitAsync(TimeSpan.FromSeconds(10)));
        Guid during = Commit(owner, "a", "b");
        var recovered = owner.RecoverPending();
        Assert.Equal(new[] { undecided, unacknowledged }.Order(), recovered.Select(r => r.Status.Id).Order());
        Assert.All(recovered, r => Assert.True(r.Status.Complete));
        Assert.True(owner.GetStatus(during).Complete);
        Assert.False(purge.IsCompleted);

        release.Set();
        Assert.Empty(Assert.Single(await purge).Errors);
    }

    // Journals written before completion times existed: 0.1.0-preview.3 and, with last_resource, 0.1.0-preview.4.
    [Theory]
    [InlineData(false, true), InlineData(false, false), InlineData(true, true), InlineData(true, false)]
    public void OlderJournalIsUpgradedAndPurgedAfterRetentionFromFirstSight(bool lastResourceColumn, bool createIfMissing)
    {
        Guid complete = Guid.NewGuid(), pending = Guid.NewGuid();
        using (var db = new SqliteConnection($"Data Source={Journal};Pooling=False"))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            string last = lastResourceColumn ? ", last_resource INTEGER NOT NULL DEFAULT 0 CHECK (last_resource IN (0, 1))" : "";
            cmd.CommandText = $"""
                CREATE TABLE transactions (
                    id TEXT PRIMARY KEY NOT NULL, deadline INTEGER NOT NULL, decision INTEGER CHECK (decision IN (1, 2))
                );
                CREATE TABLE participants (
                    tx TEXT NOT NULL REFERENCES transactions(id), resource TEXT NOT NULL, identity TEXT NOT NULL, branch TEXT NOT NULL UNIQUE,
                    acknowledged INTEGER NOT NULL DEFAULT 0 CHECK (acknowledged IN (0, 1)){last}, PRIMARY KEY (tx, resource)
                );
                INSERT INTO transactions(id,deadline,decision) VALUES ('{complete:N}', 0, 2), ('{pending:N}', 0, NULL);
                INSERT INTO participants(tx,resource,identity,branch,acknowledged) VALUES ('{complete:N}', 'a', 'a', '{Guid.NewGuid():N}', 1),
                    ('{pending:N}', 'a', 'a', '{Guid.NewGuid():N}', 0);
                """;
            cmd.ExecuteNonQuery();
        }
        var a = new Forgettable("a");
        using (var owner = new TransactionCoordinator(Journal, [a], clock, createIfMissing))
            Assert.Empty(owner.PurgeCompleted(Retention)); // The finish time is unknown, so retention starts now.
        clock.Advance(Later);
        using (var owner = new TransactionCoordinator(Journal, [a], clock, createIfMissing))
        {
            Assert.Equal(complete, Assert.Single(owner.PurgeCompleted(Retention)).Status.Id);
            Assert.Null(owner.GetStatus(pending).Decision);
            Assert.Single(a.Forgotten);
        }
    }

    private TransactionCoordinator Open(params IRecoverableResource[] resources) => new(Journal, resources, clock);

    private static Guid Commit(TransactionCoordinator owner, params string[] keys) => Commit(owner, Timeout, keys);

    private static Guid Commit(TransactionCoordinator owner, TimeSpan timeout, params string[] keys)
    {
        using var tx = owner.Begin(timeout);
        foreach (var key in keys) tx.Rent(key).Dispose();
        tx.Commit();
        return tx.Id;
    }

    // What a killed owner leaves behind: no decision, and a decision whose delivery was not acknowledged.
    private (Guid Undecided, Guid Unacknowledged) WritePending()
    {
        using (Open()) { }
        Guid undecided = Guid.NewGuid(), unacknowledged = Guid.NewGuid();
        using var db = new SqliteConnection($"Data Source={Journal};Pooling=False");
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = $"""
            INSERT INTO transactions(id,deadline,decision) VALUES ('{undecided:N}', 0, NULL), ('{unacknowledged:N}', 0, 2);
            INSERT INTO participants(tx,resource,identity,branch) VALUES ('{undecided:N}', 'a', 'a', '{Guid.NewGuid():N}'),
                ('{unacknowledged:N}', 'a', 'a', '{Guid.NewGuid():N}');
            """;
        cmd.ExecuteNonQuery();
        return (undecided, unacknowledged);
    }

    private sealed class Clock : TimeProvider
    {
        private long ticks = DateTimeOffset.UtcNow.UtcTicks;
        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref ticks), TimeSpan.Zero);
        public void Advance(TimeSpan by) => Interlocked.Add(ref ticks, by.Ticks);
    }

    private class Plain(string key) : IIsolatedTransactionResource
    {
        public string Key { get; } = key;
        public string RecoveryIdentity { get; init; } = key;
        public ITransactionBranch Start(BranchId id, TimeSpan remaining, IsolationLevel isolation) => Start(id, remaining);
        public ITransactionBranch Start(BranchId id, TimeSpan remaining)
        {
            var db = new SqliteConnection("Data Source=:memory:");
            db.Open();
            return new Branch(db);
        }
        public void Resolve(BranchId id, Decision decision) { }
    }

    private sealed class Forgettable(string key) : Plain(key), IForgettableResource
    {
        public volatile bool Fail;
        public int Attempts;
        public Action? OnForget;
        public List<BranchId> Forgotten { get; } = [];

        public void Forget(BranchId id)
        {
            Interlocked.Increment(ref Attempts);
            OnForget?.Invoke();
            if (Fail) throw new IOException("Target unreachable.");
            lock (Forgotten) Forgotten.Add(id);
        }
    }

    private sealed class Branch(DbConnection connection) : ITransactionBranch
    {
        public DbConnection Connection => connection;
        public PrepareVote Prepare() => PrepareVote.Prepared;
        public void EndForRollback() { }
        public void Dispose() => connection.Dispose();
    }
}
