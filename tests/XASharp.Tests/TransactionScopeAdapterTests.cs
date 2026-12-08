using System.Data.Common;
using System.Transactions;
using XASharp.SystemTransactions;
using Xunit;

namespace XASharp.Tests;

public sealed partial class CoordinatorTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OrderedRemoteWorkUsesOneBranchAndVotesOnlyAtCompletion(bool overlap)
    {
        var remote = new OrderedParticipant();
        using var owner = new TransactionCoordinator(Journal, [remote]);
        var adapter = new TransactionScopeAdapter(owner, Timeout);
        using var scope = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled);
        var first = adapter.ExecuteRemoteAsync("ledger", "first");
        var id = adapter.CurrentTransactionId!.Value;
        if (overlap) await Assert.ThrowsAsync<InvalidOperationException>(() => adapter.ExecuteRemoteAsync("ledger", "overlap"));
        remote.ReleaseFirst.SetResult();
        await first;
        if (!overlap)
        {
            for (int n = 2; n <= 5; n++) await adapter.ExecuteRemoteAsync("ledger", "next");
        }
        var branch = Assert.Single(owner.GetStatus(id).Participants).Branch;
        Assert.All(remote.Operations, op => Assert.Equal(branch, op.Branch));
        Assert.Equal(Enumerable.Range(1, overlap ? 1 : 5), remote.Operations.Select(op => op.Sequence));
        Assert.Empty(remote.Votes);
        scope.Complete();
        if (overlap) Assert.Throws<TransactionAbortedException>(scope.Dispose);
        else scope.Dispose();
        Assert.Equal(overlap ? Array.Empty<(BranchId, int)>() : [(branch, 5)], remote.Votes);
        Assert.Equal((branch, overlap ? Decision.Rollback : Decision.Commit), Assert.Single(remote.Deliveries));
    }

    private sealed class OrderedParticipant : IMultiRequestTransactionResource<string>
    {
        public string Key => "ledger";
        public string RecoveryIdentity => "test-ordered-ledger";
        public TaskCompletionSource ReleaseFirst { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<(BranchId Branch, int Sequence)> Operations { get; } = [];
        public List<(BranchId, int)> Votes { get; } = [];
        public List<(BranchId, Decision)> Deliveries { get; } = [];
        public Task ExecuteAsync(BranchId branch, int sequence, DateTimeOffset deadline, System.Data.IsolationLevel isolation,
            string work, CancellationToken token)
        {
            Operations.Add((branch, sequence));
            return ReleaseFirst.Task;
        }
        public void Prepare(BranchId branch, int lastSequence) => Votes.Add((branch, lastSequence));
        public void Resolve(BranchId branch, Decision decision) => Deliveries.Add((branch, decision));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingOrOutstandingRemoteVoteVetoesComplete(bool finishBeforeReply)
    {
        var remote = new PausedParticipant();
        using var owner = new TransactionCoordinator(Journal, [remote]);
        var adapter = new TransactionScopeAdapter(owner, Timeout);
        using var scope = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled);
        var work = adapter.ExecuteRemoteAsync("remote", "write");
        var status = owner.GetStatus(adapter.CurrentTransactionId!.Value);
        Assert.Equal(remote.Branch, Assert.Single(status.Participants).Branch);
        Assert.Null(status.Decision);
        Assert.Empty(owner.RecoverPending()); // A live request cannot be reclaimed by local recovery.
        if (!finishBeforeReply)
        {
            remote.Reply.SetException(new IOException("Response lost."));
            await Assert.ThrowsAsync<IOException>(() => work);
        }
        scope.Complete();
        Assert.Throws<TransactionAbortedException>(scope.Dispose);
        if (finishBeforeReply)
        {
            remote.Reply.SetResult();
            await work;
        }
        var final = owner.GetStatus(status.Id);
        Assert.True(final.Complete);
        Assert.Equal(Decision.Rollback, final.Decision);
        Assert.Equal([Decision.Rollback], remote.Deliveries);
    }

    private sealed class PausedParticipant : IRemoteTransactionResource<string>
    {
        public string Key => "remote";
        public string RecoveryIdentity => "test-participant";
        public BranchId Branch { get; private set; }
        public TaskCompletionSource Reply { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<Decision> Deliveries { get; } = [];
        public Task PrepareAsync(BranchId id, DateTimeOffset deadline, System.Data.IsolationLevel isolation,
            string work, CancellationToken token)
        {
            Branch = id;
            return Reply.Task;
        }
        public void Resolve(BranchId branch, Decision decision) => Deliveries.Add(decision);
    }

    [Fact]
    public async Task ConnectionJoinsAtOpenAndReopensInTheCurrentScope()
    {
        var resource = new Resource("orders");
        using var owner = new TransactionCoordinator(Journal, [resource]);
        var adapter = new TransactionScopeAdapter(owner, Timeout);
        using var source = adapter.CreateDataSource("orders");
        using DbConnection connection = source.CreateConnection();
        Assert.Equal(System.Data.ConnectionState.Closed, connection.State);
        Assert.Throws<InvalidOperationException>(connection.Open);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connection.OpenAsync(new CancellationToken(true)));
        Assert.Equal(0, resource.Starts);

        Guid first;
        using (var scope = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
        {
            connection.Open();
            first = adapter.CurrentTransactionId!.Value;
            Assert.Throws<InvalidOperationException>(connection.Open);
            Assert.Throws<NotSupportedException>(() => connection.BeginTransaction());
            using var oldCommand = connection.CreateCommand();
            oldCommand.CommandText = "SELECT 1";
            Assert.Equal(1L, oldCommand.ExecuteScalar());
            connection.Close();
            await connection.OpenAsync();
            Assert.Equal(first, adapter.CurrentTransactionId);
            Assert.Equal(1, resource.Starts);
            Assert.Throws<ObjectDisposedException>(() => oldCommand.ExecuteScalar());
            await connection.CloseAsync();
            scope.Complete();
        }
        Assert.Equal(Decision.Commit, owner.GetStatus(first).Decision);

        using (var scope = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
        {
            await connection.OpenAsync();
            Assert.NotEqual(first, adapter.CurrentTransactionId);
            connection.Dispose();
            Assert.Throws<ObjectDisposedException>(connection.Open);
        }
        Assert.Equal([Decision.Commit, Decision.Rollback], resource.Deliveries);
    }

    [Fact]
    public void AmbientPrepareVetoPreventsCoordinatorCommit()
    {
        var resource = new Resource("orders");
        using var owner = new TransactionCoordinator(Journal, [resource]);
        var adapter = new TransactionScopeAdapter(owner, Timeout);
        var veto = new VetoOnPrepare();
        Guid id = default;
        Assert.Throws<TransactionAbortedException>(() =>
        {
            using var scope = new TransactionScope();
            adapter.OpenConnection("orders").Dispose();
            id = adapter.CurrentTransactionId!.Value;
            Transaction.Current!.EnlistVolatile(veto, EnlistmentOptions.None);
            scope.Complete();
        });
        Assert.True(veto.Voted);
        Assert.False(resource.Prepared);
        Assert.Equal(Decision.Rollback, owner.GetStatus(id).Decision);
        Assert.Equal(Decision.Rollback, Assert.Single(resource.Deliveries));
    }

    private sealed class VetoOnPrepare : IEnlistmentNotification
    {
        public bool Voted { get; private set; }
        public void Prepare(PreparingEnlistment enlistment)
        {
            Voted = true;
            enlistment.ForceRollback();
        }
        public void Commit(Enlistment enlistment) => enlistment.Done();
        public void Rollback(Enlistment enlistment) => enlistment.Done();
        public void InDoubt(Enlistment enlistment) => enlistment.Done();
    }

    [Fact]
    public void ScopeKeepsItsDurableCommitAfterLostDelivery()
    {
        var rm = new Resource("one") { LostReplies = 1 };
        using var owner = new TransactionCoordinator(Journal, [rm]);
        var adapter = new TransactionScopeAdapter(owner, Timeout);
        Guid id;
        using (var scope = new TransactionScope())
        {
            adapter.OpenConnection("one").Dispose();
            id = adapter.CurrentTransactionId!.Value;
            scope.Complete();
        }
        Assert.Equal(Decision.Commit, owner.GetStatus(id).Decision);
        Assert.False(owner.GetStatus(id).Complete);
        Assert.True(Assert.Single(owner.RecoverPending()).Status.Complete);
        Assert.Equal([Decision.Commit, Decision.Commit], rm.Deliveries);
    }

    [Fact]
    public void OpenHandleAtScopeCompletionVetoesCommitAndCannotBeReused()
    {
        var rm = new Resource("one");
        using var owner = new TransactionCoordinator(Journal, [rm]);
        var adapter = new TransactionScopeAdapter(owner, Timeout);
        DbConnection? leaked = null;
        try
        {
            Assert.Throws<TransactionAbortedException>(() =>
            {
                using var scope = new TransactionScope();
                leaked = adapter.OpenConnection("one");
                scope.Complete();
            });
            Assert.Throws<InvalidOperationException>(() => leaked!.CreateCommand());
        }
        finally { leaked?.Dispose(); }
        Assert.Equal(Decision.Rollback, Assert.Single(rm.Deliveries));
        Assert.False(rm.Prepared);
    }

    [Fact]
    public async Task RequiresNewAndSuppressionKeepOuterConnectionIsolated()
    {
        var rm = new Resource("one");
        using var owner = new TransactionCoordinator(Journal, [rm]);
        var adapter = new TransactionScopeAdapter(owner, Timeout);
        Assert.Throws<InvalidOperationException>(() => adapter.OpenConnection("one"));
        using var outer = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled);
        using (var connection = adapter.OpenConnection("one"))
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT 1";
            var outerId = adapter.CurrentTransactionId;
            using (var suppressed = new TransactionScope(TransactionScopeOption.Suppress, TransactionScopeAsyncFlowOption.Enabled))
            {
                Assert.Throws<InvalidOperationException>(() => command.ExecuteScalar());
                Assert.Throws<InvalidOperationException>(() => adapter.OpenConnection("one"));
            }
            using (var independent = new TransactionScope(TransactionScopeOption.RequiresNew, TransactionScopeAsyncFlowOption.Enabled))
            {
                using var inner = await adapter.OpenConnectionAsync("one");
                Assert.NotEqual(outerId, adapter.CurrentTransactionId);
                Assert.Throws<InvalidOperationException>(() => command.ExecuteScalar());
                // Omitting Complete rolls back only this RequiresNew scope.
            }
            Assert.Equal(outerId, adapter.CurrentTransactionId);
            Assert.Equal(1L, await command.ExecuteScalarAsync());
            connection.Close();
            using var next = adapter.OpenConnection("one");
            Assert.Throws<ObjectDisposedException>(() => command.ExecuteScalar());
        }
        outer.Complete();
    }

    [Fact]
    public void ConflictingSinglePhaseOwnerAbortsScopeBeforeStartingAnotherBranch()
    {
        var rm = new Resource("one");
        using var owner = new TransactionCoordinator(Journal, [rm]);
        var adapter = new TransactionScopeAdapter(owner, Timeout);
        Assert.Throws<TransactionAbortedException>(() =>
        {
            using var scope = new TransactionScope();
            adapter.OpenConnection("one").Dispose();
            var other = new TransactionScopeAdapter(owner, Timeout);
            Assert.Throws<TransactionException>(() => other.OpenConnection("one"));
            scope.Complete();
        });
        Assert.Equal(1, rm.Starts);
        Assert.Equal(Decision.Rollback, Assert.Single(rm.Deliveries));
    }

    [Fact]
    public async Task ConcurrentFirstOpensJoinTheSameParticipant()
    {
        using var owner = new TransactionCoordinator(Journal, [new Resource("a"), new Resource("b")]);
        var adapter = new TransactionScopeAdapter(owner, Timeout);
        Guid id;
        using (var scope = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
        {
            var ids = await Task.WhenAll(new[] { "a", "b" }.Select(key => Task.Run(() =>
            {
                using var connection = adapter.OpenConnection(key);
                return adapter.CurrentTransactionId!.Value;
            })));
            id = Assert.Single(ids.Distinct());
            scope.Complete();
        }
        var status = owner.GetStatus(id);
        Assert.True(status.Complete);
        Assert.Equal(Decision.Commit, status.Decision);
        Assert.Equal(2, status.Participants.Count);
    }
}
