using System.Runtime.Versioning;
using System.Transactions;
using Dapper;
using Microsoft.Data.SqlClient;
using Xunit;

namespace XASharp.IntegrationTests;

public sealed class WindowsDtcTheoryAttribute : TheoryAttribute
{
    public WindowsDtcTheoryAttribute()
    {
        Skip = XaFactAttribute.ConfigurationSkip;
        if (!OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable("SQLCLIENT_XA_MSDTC_TESTS") != "1")
            Skip = "Set SQLCLIENT_XA_MSDTC_TESTS=1 on a Windows client configured for MSDTC with the test server.";
    }
}

[Trait("Subject", "SqlClient")]
public sealed class DistributedTransactionScopeTests
{
    [WindowsDtcTheory]
    [InlineData(true)]
    [InlineData(false)]
    [SupportedOSPlatform("windows")]
    public async Task TwoPhysicalConnectionsPromoteAndFollowTheScopeDecision(bool completeScope)
    {
        TransactionManager.ImplicitDistributedTransactions = true;
        var settings = new SqlConnectionStringBuilder(BranchTests.ConnectionString) { Enlist = true, Pooling = false };
        var firstId = Guid.NewGuid();
        var secondId = Guid.NewGuid();
        var ids = new { firstId, secondId };
        using var observer = new SqlConnection(BranchTests.ConnectionString);
        try
        {
            using (var scope = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
            {
                using var first = new SqlConnection(settings.ConnectionString);
                using var second = new SqlConnection(settings.ConnectionString);
                await first.OpenAsync();
                Assert.Equal(Guid.Empty, Transaction.Current!.TransactionInformation.DistributedIdentifier);
                await second.OpenAsync();
                Assert.NotEqual(first.ClientConnectionId, second.ClientConnectionId);
                Assert.NotEqual(Guid.Empty, Transaction.Current!.TransactionInformation.DistributedIdentifier);
                const string insert = "INSERT dbo.SqlClientXaProbe (Id) VALUES (@id)";
                Assert.Equal(1, await first.ExecuteAsync(insert, new { id = firstId }));
                Assert.Equal(1, await second.ExecuteAsync(insert, new { id = secondId }));
                if (completeScope) scope.Complete();
            }
            var rows = await observer.QueryAsync<Guid>(
                "SELECT Id FROM dbo.SqlClientXaProbe WHERE Id IN (@firstId, @secondId)", ids);
            if (completeScope) Assert.Equal(new[] { firstId, secondId }.Order(), rows.Order());
            else Assert.Empty(rows);
        }
        finally
        {
            await observer.ExecuteAsync("DELETE dbo.SqlClientXaProbe WHERE Id IN (@firstId, @secondId)", ids);
        }
    }
}
