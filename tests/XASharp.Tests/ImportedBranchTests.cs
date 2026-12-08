using Microsoft.Data.Sqlite;
using XASharp.SystemTransactions;
using Xunit;

namespace XASharp.Tests;

public sealed class ImportedBranchTests
{
    [Fact]
    public async Task ConcurrentRequestsBindTheirOwnSessionsAndReuseThemAfterLogicalClose()
    {
        using var source = new ImportedBranchDataSource();
        using var outside = source.CreateConnection();
        Assert.Throws<InvalidOperationException>(outside.Open);
        var bothOpened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int count = 0;
        async Task Run(int value)
        {
            using var physical = new SqliteConnection("Data Source=:memory:");
            physical.Open();
            using var scope = source.Enter(physical);
            await using var logical = source.CreateConnection();
            Assert.IsType<ScopeConnection>(logical);
            await logical.OpenAsync();
            using var write = logical.CreateCommand();
            write.CommandText = "CREATE TABLE sample(value INTEGER); INSERT INTO sample VALUES ($v)";
            write.Parameters.Add(new SqliteParameter("$v", value));
            await write.ExecuteNonQueryAsync();
            if (Interlocked.Increment(ref count) == 2) bothOpened.SetResult();
            await bothOpened.Task.WaitAsync(TimeSpan.FromSeconds(5));
            logical.Close();
            await logical.OpenAsync();
            using var read = logical.CreateCommand();
            read.CommandText = "SELECT value FROM sample";
            Assert.Equal((long)value, await read.ExecuteScalarAsync());
            logical.Close();
            scope.Seal();
            Assert.Throws<InvalidOperationException>(logical.Open);
        }
        await Task.WhenAll(Run(1), Run(2));
    }

    [Fact]
    public async Task UnreturnedConnectionVetoesPrepareAndEscapedExecutionContextExpires()
    {
        using var source = new ImportedBranchDataSource();
        using var physical = new SqliteConnection("Data Source=:memory:");
        physical.Open();
        using var logical = source.CreateConnection();
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task escaped;
        using (var scope = source.Enter(physical))
        {
            logical.Open();
            escaped = Task.Run(async () =>
            {
                await released.Task;
                Assert.Throws<InvalidOperationException>(() => logical.CreateCommand());
                using var other = source.CreateConnection();
                Assert.Throws<InvalidOperationException>(other.Open);
            });
            Assert.Throws<InvalidOperationException>(scope.Seal);
        }
        released.SetResult();
        await escaped;
    }
}
