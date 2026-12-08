using Dapper;
using Microsoft.Data.SqlClient;
using XASharp.SqlServer.Xa;
using Xunit;

namespace XASharp.IntegrationTests;

public sealed class TwoInstanceFactAttribute : XaFactAttribute
{
    public TwoInstanceFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("SQLCLIENT_XA_SECOND_TESTS") != "1")
            Skip = "Set SQLCLIENT_XA_SECOND_TESTS=1 and provide a second SQL Server test instance.";
    }
}

public sealed class TwoInstanceTests
{
    [TwoInstanceFact]
    public void SeparateInstancesPrepareAndCommitBranchesOfOneGlobalId()
    {
        var first = BranchTests.ConnectionString;
        var second = new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SQLCLIENT_XA_SECOND_CONNECTION"));
        if (!string.Equals(second.InitialCatalog, "SqlClientXaTest", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Set SQLCLIENT_XA_SECOND_CONNECTION with Database=SqlClientXaTest.");
        second.Enlist = false;
        var endpoints = new[] { first, second.ConnectionString };
        var id = Guid.NewGuid();
        var branches = new[] { new XaXid(0x53515841, id.ToByteArray(), [1]), new XaXid(0x53515841, id.ToByteArray(), [2]) };
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < endpoints.Length; i++)
        {
            using var check = new SqlConnection(endpoints[i]);
            Assert.True(names.Add(check.ExecuteScalar<string>("SELECT CONVERT(nvarchar(128), SERVERPROPERTY('ServerName'))")!));
        }
        for (int i = 0; i < endpoints.Length; i++)
        {
            using var rm = XaResource.Open(endpoints[i]);
            rm.Start(branches[i]).Execute("INSERT dbo.SqlClientXaProbe (Id) VALUES (@id)", new { id });
            Assert.Equal(XaVote.Ok, rm.End());
            Assert.Equal(XaVote.Ok, rm.Prepare(branches[i]));
        }
        for (int i = 0; i < endpoints.Length; i++)
        {
            using var rm = XaResource.Open(endpoints[i]);
            var recovered = rm.Recover();
            Assert.Contains(branches[i], recovered);
            Assert.DoesNotContain(branches[1 - i], recovered);
            rm.Commit(branches[i]);
            using var observer = new SqlConnection(endpoints[i]);
            Assert.Equal(1, observer.Execute("DELETE dbo.SqlClientXaProbe WHERE Id = @id", new { id }));
        }
    }
}
