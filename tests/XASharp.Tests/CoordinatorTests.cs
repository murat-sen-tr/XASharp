using System.Data.Common;
using Microsoft.Data.Sqlite;
using XASharp;
using Xunit;

namespace XASharp.Tests;

[Trait("Subject", "TransactionCoordinator")]
public sealed partial class CoordinatorTests : IDisposable
{
    private readonly string directory = Directory.CreateTempSubdirectory("sqlxa-journal-").FullName;
    private string Journal => Path.Combine(directory, "journal.db");
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(1);
    public void Dispose() => Directory.Delete(directory, recursive: true);

    [Fact]
    public async Task AmbientLeasesReuseOneConnectionAndExcludeOverlappingBorrowers()
    {
        var rm = new Resource("first");
        using var owner = new TransactionCoordinator(Journal, [rm]);
        using var tx = owner.Begin(Timeout);
        using (tx.Enter())
        {
            DbConnection physical;
            using (var lease = owner.Rent("first"))
            {
                physical = lease.Connection;
                Assert.Throws<InvalidOperationException>(() => owner.Rent("first"));
                Assert.Throws<InvalidOperationException>(tx.Commit);
                Assert.Empty(owner.RecoverPending());
            }
            await Task.Yield();
            using var next = owner.Rent("first");
            Assert.Same(physical, next.Connection);
        }
        Assert.Null(TransactionContext.Current);
        tx.Commit();
        var status = owner.GetStatus(tx.Id);
        Assert.Equal(Decision.Commit, status.Decision);
        Assert.True(status.Complete);
        Assert.Equal(1, rm.Starts);
        Assert.Single(rm.Deliveries);
    }

    [Fact]
    public void PrepareFailureRollsBackAllEnlistedIncludingPrepared()
    {
        var a = new Resource("a");
        var b = new Resource("b") { RejectPrepare = true };
        using var owner = new TransactionCoordinator(Journal, [a, b]);
        using var tx = owner.Begin(Timeout);
        tx.Rent("a").Dispose();
        tx.Rent("b").Dispose();
        Assert.Throws<InvalidOperationException>(tx.Commit);
        Assert.True(owner.GetStatus(tx.Id).Complete);
        Assert.Equal(Decision.Rollback, Assert.Single(a.Deliveries));
        Assert.Equal(Decision.Rollback, Assert.Single(b.Deliveries));
    }

    [Fact]
    public void DeadlineDuringLastPreparePreventsCommit()
    {
        var clock = new AdjustableClock();
        var rm = new Resource("one") { OnPrepare = () => clock.Now += TimeSpan.FromHours(1) };
        using var owner = new TransactionCoordinator(Journal, [rm], clock);
        using var tx = owner.Begin(Timeout);
        tx.Rent("one").Dispose();
        Assert.Throws<InvalidOperationException>(tx.Commit);
        Assert.Equal(Decision.Rollback, Assert.Single(rm.Deliveries));
    }

    [Fact]
    public async Task IdleDeadlineTriggersRollback()
    {
        var rm = new Resource("one");
        using var owner = new TransactionCoordinator(Journal, [rm]);
        using var tx = owner.Begin(TimeSpan.FromMilliseconds(400));
        tx.Rent("one").Dispose();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        while (!owner.GetStatus(tx.Id).Complete) await Task.Delay(25, deadline.Token);
        Assert.Equal(Decision.Rollback, owner.GetStatus(tx.Id).Decision);
    }

    [Fact]
    public void ClosedPhysicalSessionVetoesCommitEvenIfCallerReopensIt()
    {
        var rm = new Resource("one");
        using var owner = new TransactionCoordinator(Journal, [rm]);
        using var tx = owner.Begin(Timeout);
        using (var lease = tx.Rent("one"))
        {
            lease.Connection.Close();
            lease.Connection.Open();
        }
        Assert.Throws<InvalidOperationException>(tx.Commit);
        Assert.Equal(Decision.Rollback, Assert.Single(rm.Deliveries));
    }

    [Fact]
    public void RollbackOnlyRefusesNewWorkAndCommit()
    {
        var rm = new Resource("one");
        using var owner = new TransactionCoordinator(Journal, [rm]);
        using var tx = owner.Begin(Timeout);
        tx.Rent("one").Dispose();
        tx.SetRollbackOnly("validation failed");
        Assert.Throws<InvalidOperationException>(() => tx.Rent("one"));
        Assert.Throws<InvalidOperationException>(tx.Commit);
        Assert.Equal(Decision.Rollback, Assert.Single(rm.Deliveries));
        Assert.False(rm.Prepared);
    }

    [Fact]
    public void ReadOnlyVoteSkipsPhaseTwo()
    {
        var rm = new Resource("one") { Vote = PrepareVote.ReadOnly };
        using var owner = new TransactionCoordinator(Journal, [rm]);
        using var tx = owner.Begin(Timeout);
        tx.Rent("one").Dispose();
        tx.Commit();
        Assert.True(owner.GetStatus(tx.Id).Complete);
        Assert.Empty(rm.Deliveries);
    }

    [Fact]
    public void RecoveryPreservesDurableCommitAndChecksResourceBinding()
    {
        var rm = new Resource("one") { LostReplies = 1 };
        Guid id;
        using (var owner = new TransactionCoordinator(Journal, [rm]))
        using (var tx = owner.Begin(Timeout))
        {
            id = tx.Id;
            tx.Rent("one").Dispose();
            Assert.Equal(id, Assert.Throws<RecoveryRequiredException>(tx.Commit).TransactionId);
            Assert.Equal(Decision.Commit, owner.GetStatus(id).Decision);
            Assert.False(owner.GetStatus(id).Complete);
        }
        var wrong = new Resource("one") { RecoveryIdentity = "replacement" };
        using (var owner = new TransactionCoordinator(Journal, [wrong]))
        {
            var pending = Assert.Single(owner.RecoverPending());
            Assert.False(pending.Status.Complete);
            Assert.Single(pending.Errors);
            Assert.Empty(wrong.Deliveries);
        }
        using (var owner = new TransactionCoordinator(Journal, [rm]))
        {
            Assert.True(Assert.Single(owner.RecoverPending()).Status.Complete);
            Assert.Empty(owner.RecoverPending());
            Assert.Equal([Decision.Commit, Decision.Commit], rm.Deliveries);
        }
    }

    [Fact]
    public void RecoveryOnlyOpenRequiresAnExistingJournal()
    {
        Assert.Throws<SqliteException>(() => new TransactionCoordinator(Journal, [], createJournalIfMissing: false));
        Assert.False(File.Exists(Journal));
        File.WriteAllBytes(Journal, []);
        Assert.Throws<SqliteException>(() => new TransactionCoordinator(Journal, [], createJournalIfMissing: false));
        using (var owner = new TransactionCoordinator(Journal, []))
            using (var tx = owner.Begin(Timeout)) tx.Commit();
        using var recovered = new TransactionCoordinator(Journal, [], createJournalIfMissing: false);
        Assert.Empty(recovered.RecoverPending());
    }

    [Fact]
    public async Task RecoveryServiceRetriesUntilConfirmedAndCanBeStopped()
    {
        var first = new Resource("first") { LostReplies = 2 };
        var second = new Resource("second");
        using var owner = new TransactionCoordinator(Journal, [first, second]);
        using var tx = owner.Begin(Timeout);
        tx.Rent("first").Dispose();
        tx.Rent("second").Dispose();
        Assert.Throws<RecoveryRequiredException>(tx.Commit);
        Assert.Equal(Decision.Commit, Assert.Single(second.Deliveries));
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var reports = new List<RecoveryResult>();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => owner.RunRecoveryAsync(TimeSpan.FromMilliseconds(20), result =>
        {
            reports.Add(result);
            if (result.Status.Complete) stop.Cancel();
        }, stop.Token));
        Assert.Equal([false, true], reports.Select(result => result.Status.Complete));
        Assert.Single(reports[0].Errors);
        Assert.Empty(reports[1].Errors);
        Assert.Single(second.Deliveries);
        Assert.Equal([Decision.Commit, Decision.Commit, Decision.Commit], first.Deliveries);
    }

    [Fact]
    public void ExclusiveOwnerPreventsTwoManagersFromRecoveringSameJournal()
    {
        using (var owner = new TransactionCoordinator(Journal, []))
            Assert.Throws<IOException>(() => new TransactionCoordinator(Journal, []));
        using var next = new TransactionCoordinator(Journal, []);
        Assert.Empty(next.RecoverPending());
    }

    [Fact]
    public void DisposalWithOutstandingLeaseDefersRollbackUntilReturn()
    {
        var rm = new Resource("one");
        using var owner = new TransactionCoordinator(Journal, [rm]);
        var tx = owner.Begin(Timeout);
        var lease = tx.Rent("one");
        tx.Dispose();
        Assert.Null(owner.GetStatus(tx.Id).Decision);
        lease.Dispose();
        lease.Dispose();
        Assert.True(owner.GetStatus(tx.Id).Complete);
        Assert.Equal(Decision.Rollback, Assert.Single(rm.Deliveries));
    }

    [Fact]
    public void RejectsAnIndependentOwnerInsideTransactionScope()
    {
        using var owner = new TransactionCoordinator(Journal, []);
        using var outer = new System.Transactions.TransactionScope();
        Assert.Throws<NotSupportedException>(() => owner.Begin(Timeout));
    }

    [Fact]
    public async Task SuppressingTransactionScopeAllowsIndependentWorkAndRestoresTheOuterScope()
    {
        var resource = new Resource("sql");
        using var owner = new TransactionCoordinator(Journal, [resource]);
        using (var outer = new System.Transactions.TransactionScope(System.Transactions.TransactionScopeAsyncFlowOption.Enabled))
        {
            var ambient = System.Transactions.Transaction.Current;
            using (var suppressed = new System.Transactions.TransactionScope(
                System.Transactions.TransactionScopeOption.Suppress, System.Transactions.TransactionScopeAsyncFlowOption.Enabled))
            {
                await Task.Yield();
                using var tx = owner.Begin(Timeout);
                tx.Rent("sql").Dispose();
                tx.Commit();
                suppressed.Complete();
            }
            await Task.Yield();
            Assert.Same(ambient, System.Transactions.Transaction.Current);
            Assert.Throws<NotSupportedException>(() => owner.Begin(Timeout));
        }
        Assert.Equal(Decision.Commit, Assert.Single(resource.Deliveries));
    }

    [Fact]
    public void FailedParticipantStartVetoesCommitAndResolvesTheJournaledBranches()
    {
        var first = new Resource("first");
        var failing = new Resource("second") { RejectStart = true };
        using var owner = new TransactionCoordinator(Journal, [first, failing]);
        using var tx = owner.Begin(Timeout);
        tx.Rent("first").Dispose();
        Assert.Throws<IOException>(() => tx.Rent("second"));
        Assert.Throws<InvalidOperationException>(() => tx.Rent("first"));
        Assert.Throws<InvalidOperationException>(tx.Commit);

        var status = owner.GetStatus(tx.Id);
        Assert.True(status.Complete);
        Assert.Equal(Decision.Rollback, status.Decision);
        Assert.Equal(new[] { "first", "second" }, status.Participants.Select(p => p.Resource).Order());
        Assert.Equal(Decision.Rollback, Assert.Single(first.Deliveries));
        Assert.Equal(Decision.Rollback, Assert.Single(failing.Deliveries));
        Assert.False(first.Prepared);
    }

    [Fact]
    public async Task NestedAmbientOwnershipRejectsAnotherTransactionAndOverlappingLeases()
    {
        var resource = new Resource("sql");
        using var owner = new TransactionCoordinator(Journal, [resource]);
        using var otherOwner = new TransactionCoordinator(Path.Combine(directory, "other.db"), [resource]);
        using var first = owner.Begin(Timeout);
        using var second = owner.Begin(Timeout);
        using (first.Enter())
        {
            using (first.Enter())
            {
                Assert.Throws<InvalidOperationException>(() => second.Enter());
                Assert.Throws<InvalidOperationException>(() => otherOwner.Rent("sql"));
                using var lease = owner.Rent("sql");
                await Task.Run(() =>
                {
                    Assert.Same(first, TransactionContext.Current);
                    Assert.Throws<InvalidOperationException>(() => owner.Rent("sql"));
                });
            }
            using var returned = owner.Rent("sql");
            returned.Dispose();
            Assert.Throws<ObjectDisposedException>(() => returned.Connection);
        }
        Assert.Null(TransactionContext.Current);
        first.Commit();
        Assert.Throws<ObjectDisposedException>(() => first.Rent("sql"));
        Assert.Throws<ObjectDisposedException>(() => first.Enter());
        Assert.Throws<InvalidOperationException>(() => owner.Rent("sql"));
        Assert.Equal(1, resource.Starts);
    }

    private sealed class AdjustableClock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Resource(string key) : IIsolatedTransactionResource
    {
        public string Key { get; } = key;
        public string RecoveryIdentity { get; init; } = key;
        public int Starts;
        public bool RejectStart;
        public bool Prepared;
        public bool RejectPrepare;
        public int LostReplies;
        public Action? OnPrepare;
        public PrepareVote Vote;
        public List<Decision> Deliveries { get; } = [];

        public ITransactionBranch Start(BranchId id, TimeSpan remaining, System.Data.IsolationLevel isolation) => Start(id, remaining);

        public ITransactionBranch Start(BranchId id, TimeSpan remaining)
        {
            Starts++;
            if (RejectStart) throw new IOException("Participant failed during start.");
            var db = new SqliteConnection("Data Source=:memory:");
            db.Open();
            return new Branch(this, db);
        }

        public void Resolve(BranchId id, Decision decision)
        {
            Deliveries.Add(decision);
            if (LostReplies == 0) return;
            LostReplies--;
            throw new IOException("Lost participant acknowledgement.");
        }

        private sealed class Branch(Resource owner, DbConnection connection) : ITransactionBranch
        {
            public DbConnection Connection => connection;
            public PrepareVote Prepare()
            {
                if (owner.RejectPrepare) throw new InvalidOperationException("Rejected prepare.");
                owner.Prepared = true;
                owner.OnPrepare?.Invoke();
                return owner.Vote;
            }
            public void EndForRollback() { }
            public void Dispose() => connection.Dispose();
        }
    }
}
