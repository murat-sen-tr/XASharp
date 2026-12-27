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

    [Fact]
    public void LastResourceCommitsAfterEveryPrepareAndDecidesTheTransaction()
    {
        var log = new List<string>();
        var branch = new FakeBranchResource("branch") { Log = log };
        var last = new FakeLastResource("last") { Log = log };
        using var owner = new TransactionCoordinator(Journal, new IRecoverableResource[] { branch, last });
        using var tx = Begin(owner);
        var local = last.Enlist(tx);
        tx.Rent("branch").Dispose();
        last.OnCommit = () => Assert.Null(owner.GetStatus(tx.Id).Decision);
        tx.Commit();

        Assert.Equal(["attach", "prepare", "commit", "resolve Commit"], log);
        var status = owner.GetStatus(tx.Id);
        Assert.Equal(Decision.Commit, status.Decision);
        Assert.True(status.Complete);
        Assert.Equal("last", Assert.Single(status.Participants, p => p.LastResource).Resource);
        Assert.Equal(ConnectionState.Closed, local.State);
        Assert.Empty(owner.RecoverPending());
    }

    [Fact]
    public void RejectedPrepareRollsBackTheLastResourceWithoutCommittingIt()
    {
        var branch = new FakeBranchResource("branch") { RejectPrepare = true };
        var last = new FakeLastResource("last");
        using var owner = new TransactionCoordinator(Journal, new IRecoverableResource[] { branch, last });
        using var tx = Begin(owner);
        last.Enlist(tx);
        tx.Rent("branch").Dispose();
        Assert.Throws<InvalidOperationException>(tx.Commit);

        Assert.Equal(0, last.Commits);
        Assert.True(last.LocalRolledBack);
        Assert.Equal(Decision.Rollback, owner.GetStatus(tx.Id).Decision);
        Assert.True(owner.GetStatus(tx.Id).Complete);
        Assert.Equal(Decision.Rollback, Assert.Single(branch.Deliveries));
    }

    [Fact]
    public void OnlyOneLastResourceAndOneRolePerResourceAreAccepted()
    {
        var branch = new BranchAndLast("both");
        var first = new FakeLastResource("first");
        var second = new FakeLastResource("second");
        using var owner = new TransactionCoordinator(Journal, new IRecoverableResource[] { branch, first, second });
        using var tx = Begin(owner);
        tx.Rent("both").Dispose();
        using var db = Open();
        using var local = db.BeginTransaction();
        Assert.Throws<InvalidOperationException>(() => tx.EnlistLast("both", db, local));
        first.Enlist(tx);
        Assert.Throws<InvalidOperationException>(() => second.Enlist(tx));
        Assert.Equal(2, owner.GetStatus(tx.Id).Participants.Count);
        tx.Commit(); // A refused argument leaves the enlisted work usable.
        Assert.Equal(1, first.Commits);
        Assert.Equal(0, second.Commits);
    }

    [Fact]
    public void LastResourceRequiresItsOwnOpenTransactionAndASupportingResource()
    {
        var branch = new FakeBranchResource("branch");
        var last = new FakeLastResource("last");
        using var owner = new TransactionCoordinator(Journal, new IRecoverableResource[] { branch, last });
        using var tx = Begin(owner);
        using var one = Open();
        using var other = Open();
        using var local = one.BeginTransaction();
        Assert.Throws<ArgumentException>(() => tx.EnlistLast("last", other, local));
        Assert.Throws<InvalidOperationException>(() => tx.EnlistLast("branch", one, local));
        Assert.Empty(owner.GetStatus(tx.Id).Participants);
        Assert.Equal(ConnectionState.Open, one.State);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FinishedLocalTransactionIsRefusedBeforeAnythingIsJournaled(bool committed)
    {
        var last = new FakeLastResource("last");
        using var owner = new TransactionCoordinator(Journal, new IRecoverableResource[] { last });
        using var tx = Begin(owner);
        using var db = Open();
        using var local = new FinishedTransaction(db.BeginTransaction());
        if (committed) local.Commit();
        else local.Rollback();
        Assert.Throws<ArgumentException>(() => tx.EnlistLast("last", db, local));
        Assert.Empty(last.Log);
        Assert.Empty(owner.GetStatus(tx.Id).Participants);
    }

    [Fact]
    public void RefusedEnlistmentLeavesTheConnectionWithTheCaller()
    {
        var last = new FakeLastResource("last");
        using var owner = new TransactionCoordinator(Journal, new IRecoverableResource[] { last });
        using var db = Open();
        using var local = db.BeginTransaction();
        using (var tx = Begin(owner))
        {
            tx.SetRollbackOnly("earlier failure");
            Assert.Throws<InvalidOperationException>(() => tx.EnlistLast("last", db, local));
        }
        local.Commit();
        Assert.Equal(ConnectionState.Open, db.State);
    }

    // A disposed provider transaction can already serve another caller of the same pooled session.
    [Fact]
    public void LostCommitReleasesTheLocalTransactionOnceBeforeTheOutcomeIsRead()
    {
        var last = new FakeLastResource("last") { LoseCommitReply = true };
        using var owner = new TransactionCoordinator(Journal, new IRecoverableResource[] { last });
        using var tx = Begin(owner);
        var db = Open();
        var local = new FinishedTransaction(db.BeginTransaction());
        tx.EnlistLast("last", db, local);
        last.OnConfirm = () => local.Calls.Add("confirm");
        Assert.Throws<InvalidOperationException>(tx.Commit);
        // Delivering the rollback confirms it once more. The local transaction is not touched again.
        Assert.Equal(["dispose", "confirm", "confirm"], local.Calls);
    }

    [Fact]
    public void RenamedBranchKeepsTheCorrectDecisionAndOnlyWithholdsDelivery()
    {
        var branch = new FakeBranchResource("branch");
        var last = new FakeLastResource("last") { LoseCommitReply = true, CommitReachesServer = true, Unreadable = true };
        using (var owner = new TransactionCoordinator(Journal, new IRecoverableResource[] { branch, last }))
        using (var tx = Begin(owner))
        {
            last.Enlist(tx);
            tx.Rent("branch").Dispose();
            Assert.Throws<RecoveryRequiredException>(tx.Commit);
        }
        last.Unreadable = false;
        var renamed = new FakeBranchResource("branch") { RecoveryIdentity = "elsewhere" };
        using (var owner = new TransactionCoordinator(Journal, new IRecoverableResource[] { renamed, last }))
        {
            var result = Assert.Single(owner.RecoverPending());
            Assert.Equal(Decision.Commit, result.Status.Decision);
            Assert.False(result.Status.Complete);
            Assert.Single(result.Errors);
            Assert.Empty(renamed.Deliveries);
        }
        using (var owner = new TransactionCoordinator(Journal, new IRecoverableResource[] { branch, last }))
            Assert.True(Assert.Single(owner.RecoverPending()).Status.Complete);
        Assert.Equal(Decision.Commit, Assert.Single(branch.Deliveries));
    }

    [Fact]
    public void LastResourceConnectionIsLeasedExclusivelyAndBlocksCompletion()
    {
        var last = new FakeLastResource("last");
        using var owner = new TransactionCoordinator(Journal, new IRecoverableResource[] { last });
        using var tx = Begin(owner);
        var local = last.Enlist(tx);
        using (var lease = tx.Rent("last"))
        {
            Assert.Same(local, lease.Connection);
            Assert.Throws<InvalidOperationException>(() => tx.Rent("last"));
            Assert.Throws<InvalidOperationException>(tx.Commit);
        }
        tx.Commit();
        Assert.Equal(1, last.Commits);
    }

    [Fact]
    public void FailedAttachRollsBackTheCallersTransaction()
    {
        var last = new FakeLastResource("last") { RejectAttach = true };
        using var owner = new TransactionCoordinator(Journal, new IRecoverableResource[] { last });
        using var tx = Begin(owner);
        Assert.Throws<IOException>(() => last.Enlist(tx));
        Assert.Throws<InvalidOperationException>(() => tx.Rent("last"));
        Assert.Throws<InvalidOperationException>(tx.Commit);
        Assert.Equal(0, last.Commits);
        Assert.True(last.LocalRolledBack);
        Assert.True(owner.GetStatus(tx.Id).Complete);
        Assert.Equal(Decision.Rollback, owner.GetStatus(tx.Id).Decision);
    }

    [Fact]
    public void ClosedLastConnectionVetoesCommit()
    {
        var last = new FakeLastResource("last");
        using var owner = new TransactionCoordinator(Journal, new IRecoverableResource[] { last });
        using var tx = Begin(owner);
        last.Enlist(tx);
        using (var lease = tx.Rent("last")) lease.Connection.Close();
        Assert.Throws<InvalidOperationException>(tx.Commit);
        Assert.Equal(0, last.Commits);
        Assert.Equal(Decision.Rollback, owner.GetStatus(tx.Id).Decision);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LostCommitReplyIsDecidedByTheMarker(bool committed)
    {
        var branch = new FakeBranchResource("branch");
        var last = new FakeLastResource("last") { LoseCommitReply = true, CommitReachesServer = committed };
        using var owner = new TransactionCoordinator(Journal, new IRecoverableResource[] { branch, last });
        using var tx = Begin(owner);
        var local = last.Enlist(tx);
        tx.Rent("branch").Dispose();
        last.OnConfirm = () => Assert.Equal(ConnectionState.Closed, local.State); // A live session could hold the marker lock.
        if (committed) tx.Commit();
        else Assert.IsType<IOException>(Assert.Throws<InvalidOperationException>(tx.Commit).InnerException);

        var expected = committed ? Decision.Commit : Decision.Rollback;
        Assert.Equal(expected, owner.GetStatus(tx.Id).Decision);
        Assert.True(owner.GetStatus(tx.Id).Complete);
        Assert.Equal(expected, Assert.Single(branch.Deliveries));
        Assert.Equal(1, last.Commits);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void UnreadableOutcomeStaysUndecidedUntilRecoveryCanReadIt(bool committed)
    {
        var branch = new FakeBranchResource("branch");
        var last = new FakeLastResource("last") { LoseCommitReply = true, CommitReachesServer = committed, Unreadable = true };
        using var owner = new TransactionCoordinator(Journal, new IRecoverableResource[] { branch, last });
        Guid id;
        using (var tx = Begin(owner))
        {
            id = tx.Id;
            last.Enlist(tx);
            tx.Rent("branch").Dispose();
            Assert.Throws<RecoveryRequiredException>(tx.Commit);
        }
        var pending = Assert.Single(owner.RecoverPending());
        Assert.Null(pending.Status.Decision);
        Assert.Contains("last", Assert.Single(pending.Errors));
        Assert.Empty(branch.Deliveries);

        last.Unreadable = false;
        var result = Assert.Single(owner.RecoverPending());
        var expected = committed ? Decision.Commit : Decision.Rollback;
        Assert.Equal(expected, result.Status.Decision);
        Assert.True(result.Status.Complete);
        Assert.Equal(expected, Assert.Single(branch.Deliveries));
        Assert.Equal(1, last.Commits);
        Assert.Empty(owner.RecoverPending());
    }

    [Fact]
    public void UndecidedTransactionDoesNotBlockTheRecoveryOfOthers()
    {
        var branch = new FakeBranchResource("branch");
        var last = new FakeLastResource("last") { LoseCommitReply = true, Unreadable = true };
        using var owner = new TransactionCoordinator(Journal, new IRecoverableResource[] { branch, last });
        using (var stuck = Begin(owner)) { last.Enlist(stuck); Assert.Throws<RecoveryRequiredException>(stuck.Commit); }
        branch.LoseReplies = 1;
        using (var other = Begin(owner))
        {
            other.Rent("branch").Dispose();
            Assert.Throws<RecoveryRequiredException>(other.Commit);
        }
        Assert.Equal([false, true], owner.RecoverPending().Select(r => r.Status.Complete));
    }

    [Theory]
    [InlineData("identity")]
    [InlineData("missing")]
    [InlineData("not-last")]
    public void ChangedLastResourceConfigurationNeverDecides(string change)
    {
        var last = new FakeLastResource("last") { LoseCommitReply = true, CommitReachesServer = true, Unreadable = true };
        Guid id;
        using (var owner = new TransactionCoordinator(Journal, new IRecoverableResource[] { last }))
        using (var tx = Begin(owner)) { id = tx.Id; last.Enlist(tx); Assert.Throws<RecoveryRequiredException>(tx.Commit); }

        var replacement = new FakeLastResource("last") { RecoveryIdentity = "elsewhere" };
        IRecoverableResource[] resources = change switch
        {
            "identity" => [replacement],
            "missing" => [],
            _ => [new FakeBranchResource("last")]
        };
        using (var owner = new TransactionCoordinator(Journal, resources))
        {
            Assert.Single(Assert.Single(owner.RecoverPending()).Errors);
            Assert.Null(owner.GetStatus(id).Decision);
            Assert.Equal(0, replacement.Confirms);
        }
        last.Unreadable = false;
        using (var owner = new TransactionCoordinator(Journal, new IRecoverableResource[] { last }))
            Assert.Equal(Decision.Commit, Assert.Single(owner.RecoverPending()).Status.Decision);
    }

    [Fact]
    public void DecidedCommitIsAcknowledgedWithoutTouchingTheLastResource()
    {
        var branch = new FakeBranchResource("branch") { LoseReplies = 1 };
        var last = new FakeLastResource("last");
        using (var owner = new TransactionCoordinator(Journal, new IRecoverableResource[] { branch, last }))
        using (var tx = Begin(owner))
        {
            last.Enlist(tx);
            tx.Rent("branch").Dispose();
            Assert.Throws<RecoveryRequiredException>(tx.Commit);
        }
        LoseAcknowledgements(expected: 2);
        using var restarted = new TransactionCoordinator(Journal, new IRecoverableResource[] { branch, last });
        Assert.True(Assert.Single(restarted.RecoverPending()).Status.Complete);
        Assert.Equal(1, last.Commits);
        Assert.Equal(0, last.Confirms);
    }

    [Fact]
    public void FailedJournalWriteLeavesTheConnectionWithTheCaller()
    {
        var last = new FakeLastResource("last");
        new TransactionCoordinator(Journal, new IRecoverableResource[] { last }).Dispose();
        ChangeJournal("CREATE TRIGGER refuse BEFORE INSERT ON participants BEGIN SELECT RAISE(ABORT, 'disk full'); END");
        using var owner = new TransactionCoordinator(Journal, new IRecoverableResource[] { last });
        using var db = Open();
        using var local = db.BeginTransaction();
        using (var tx = Begin(owner))
        {
            Assert.ThrowsAny<Exception>(() => tx.EnlistLast("last", db, local));
            Assert.Empty(last.Log);
            Assert.Throws<InvalidOperationException>(tx.Commit);
        }
        local.Commit();
        Assert.Equal(ConnectionState.Open, db.State);
    }

    [Fact]
    public void RenamedLastResourceIsReportedEvenAfterItsCommitIsDecided()
    {
        var last = new FakeLastResource("last");
        using (var owner = new TransactionCoordinator(Journal, new IRecoverableResource[] { last }))
        using (var tx = Begin(owner))
        {
            last.Enlist(tx);
            tx.Commit();
        }
        LoseAcknowledgements(expected: 1);
        var renamed = new FakeLastResource("last") { RecoveryIdentity = "elsewhere" };
        using (var owner = new TransactionCoordinator(Journal, new IRecoverableResource[] { renamed }))
        {
            var result = Assert.Single(owner.RecoverPending());
            Assert.False(result.Status.Complete);
            Assert.Contains("no longer matches", Assert.Single(result.Errors));
        }
        using (var owner = new TransactionCoordinator(Journal, new IRecoverableResource[] { last }))
            Assert.True(Assert.Single(owner.RecoverPending()).Status.Complete);
    }

    [Fact]
    public async Task ExpiryWaitsForTheRunningCommandOnTheLastResource()
    {
        var last = new FakeLastResource("last");
        var clock = new ExpiryObserver();
        using var owner = new TransactionCoordinator(Journal, new IRecoverableResource[] { last }, clock);
        using var tx = owner.Begin(Guid.NewGuid(), TimeSpan.FromMilliseconds(300), IsolationLevel.ReadCommitted);
        last.Enlist(tx);
        using (var lease = tx.Rent("last"))
        {
            ((SqliteConnection)lease.Connection).CreateFunction("run_past_deadline", () => clock.Expired.Wait(TimeSpan.FromSeconds(10)) ? 1L : 0L);
            using var cmd = lease.Connection.CreateCommand();
            cmd.CommandText = "SELECT run_past_deadline()";
            Assert.Equal(1L, await Task.Run(cmd.ExecuteScalar));
            Assert.False(last.LocalRolledBack);
            Assert.Null(owner.GetStatus(tx.Id).Decision);
        }
        Assert.True(last.LocalRolledBack);
        Assert.Equal(0, last.Commits);
        Assert.Equal(Decision.Rollback, owner.GetStatus(tx.Id).Decision);
        Assert.True(owner.GetStatus(tx.Id).Complete);
    }

    // As if the owner had stopped right after the decision.
    private void LoseAcknowledgements(int expected) => Assert.Equal(expected, ChangeJournal("UPDATE participants SET acknowledged=0"));

    private int ChangeJournal(string sql)
    {
        using var db = new SqliteConnection($"Data Source={Journal};Pooling=False");
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteNonQuery();
    }

    private static ManagedTransaction Begin(TransactionCoordinator owner) => owner.Begin(Guid.NewGuid(), Timeout, IsolationLevel.ReadCommitted);
    private static SqliteConnection Open()
    {
        var db = new SqliteConnection("Data Source=:memory:");
        db.Open();
        return db;
    }

    private sealed class ExpiryObserver : TimeProvider
    {
        public ManualResetEventSlim Expired { get; } = new();
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            base.CreateTimer(argument => { callback(argument); Expired.Set(); }, state, dueTime, period);
    }

    // Npgsql keeps Connection set until disposal, even after the transaction has finished.
    private sealed class FinishedTransaction(DbTransaction inner) : DbTransaction
    {
        private readonly DbConnection connection = inner.Connection!;
        private bool finished;
        public List<string> Calls { get; } = [];
        protected override DbConnection? DbConnection => connection;
        public override IsolationLevel IsolationLevel =>
            finished ? throw new InvalidOperationException("This transaction has completed.") : IsolationLevel.ReadCommitted;
        public override void Commit() { Calls.Add("commit"); inner.Commit(); finished = true; }
        public override void Rollback() { Calls.Add("rollback"); inner.Rollback(); finished = true; }
        protected override void Dispose(bool disposing)
        {
            Calls.Add("dispose");
            if (disposing) inner.Dispose();
        }
    }

    private sealed class BranchAndLast(string key) : IIsolatedTransactionResource, ILastResource
    {
        private readonly FakeBranchResource branch = new(key);
        public string Key => key;
        public string RecoveryIdentity => key;
        public ITransactionBranch Start(BranchId id, TimeSpan remaining) => branch.Start(id, remaining);
        public ITransactionBranch Start(BranchId id, TimeSpan remaining, IsolationLevel isolation) => branch.Start(id, remaining, isolation);
        public void Resolve(BranchId id, Decision decision) => branch.Resolve(id, decision);
        public void Attach(BranchId id, DbConnection connection, DbTransaction transaction) => throw new InvalidOperationException("Unexpected attach.");
        public void Commit(BranchId id, DbConnection connection, DbTransaction transaction) => throw new InvalidOperationException("Unexpected commit.");
        public Decision Confirm(BranchId id) => throw new InvalidOperationException("Unexpected confirm.");
    }

    // The marker set stands in for the database. The connection is real, so lease and closure rules apply to it.
    private sealed class FakeLastResource(string key) : ILastResource
    {
        private readonly HashSet<BranchId> committed = [];
        private DbTransaction? transaction;
        public string Key { get; } = key;
        public string RecoveryIdentity { get; init; } = key;
        public List<string> Log { get; init; } = [];
        public bool RejectAttach, LoseCommitReply, CommitReachesServer, Unreadable;
        // A finished SqliteTransaction gives up its connection.
        public bool LocalRolledBack => Commits == 0 && transaction is { Connection: null };
        public Action? OnCommit, OnConfirm;
        public int Commits, Confirms;

        public DbConnection Enlist(ManagedTransaction tx)
        {
            var local = Open();
            transaction = local.BeginTransaction();
            tx.EnlistLast(Key, local, transaction);
            return local;
        }

        public void Attach(BranchId id, DbConnection connection, DbTransaction transaction)
        {
            Log.Add("attach");
            if (RejectAttach) throw new IOException("Marker was refused.");
        }

        public void Commit(BranchId id, DbConnection connection, DbTransaction transaction)
        {
            Log.Add("commit");
            Commits++;
            OnCommit?.Invoke();
            if (!LoseCommitReply || CommitReachesServer) committed.Add(id);
            if (LoseCommitReply) throw new IOException("Lost commit reply.");
            transaction.Commit();
        }

        public Decision Confirm(BranchId id)
        {
            Confirms++;
            OnConfirm?.Invoke();
            if (Unreadable) throw new TimeoutException("Marker is locked.");
            return committed.Contains(id) ? Decision.Commit : Decision.Rollback;
        }

        public void Resolve(BranchId id, Decision decision) => throw new InvalidOperationException("A last resource has no prepared branch.");
    }

    private sealed class FakeBranchResource(string key) : IIsolatedTransactionResource
    {
        public string Key { get; } = key;
        public string RecoveryIdentity { get; init; } = key;
        public List<string> Log { get; init; } = [];
        public bool RejectPrepare;
        public int LoseReplies;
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
        public void Resolve(BranchId id, Decision decision)
        {
            Log.Add($"resolve {decision}");
            Deliveries.Add(decision);
            if (LoseReplies == 0) return;
            LoseReplies--;
            throw new IOException("Lost participant acknowledgement.");
        }

        private sealed class Branch(FakeBranchResource owner, DbConnection connection) : ITransactionBranch
        {
            public DbConnection Connection => connection;
            public PrepareVote Prepare()
            {
                if (owner.RejectPrepare) throw new InvalidOperationException("Rejected prepare.");
                owner.Log.Add("prepare");
                return PrepareVote.Prepared;
            }
            public void EndForRollback() { }
            public void Dispose() => connection.Dispose();
        }
    }
}
