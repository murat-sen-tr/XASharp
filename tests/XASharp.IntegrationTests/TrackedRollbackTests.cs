using Dapper;
using Microsoft.Data.SqlClient;
using XASharp.SqlServer.Xa;
using Xunit;

namespace XASharp.IntegrationTests;

public sealed class TrackedRollbackTests
{
    [FaultFact]
    public void RollbackCannotOverrideCommittedEvidence()
    {
        var cs = BranchTests.ConnectionString;
        var xid = XaXid.Create();
        using var rm = XaResource.Open(cs);
        rm.StartTracked(xid, out long sqlId);
        Assert.Equal(XaVote.Ok, rm.End());
        Assert.Equal(XaVote.Ok, rm.Prepare(xid));
        rm.Commit(xid);

        Assert.Throws<InvalidOperationException>(() => rm.RollbackTracked(xid));
        Assert.Equal(XaBranchOutcome.Committed, XaBranchOutcomes.Read(cs, xid));
        Assert.Equal(XaBranchOutcome.Committed, XaBranchOutcomes.Read(cs, sqlId));
    }

    [FaultFact]
    public void LockedOrOrphanedMarkerKeepsRollbackUnconfirmed()
    {
        var cs = BranchTests.ConnectionString;
        var xid = XaXid.Create();
        var key = new { key = xid.ToString() };
        using var rm = XaResource.Open(cs);
        using var session = new SqlConnection(cs);
        session.Open();
        using (var tx = session.BeginTransaction())
        {
            session.Execute("INSERT dbo.XaBranchCommit(Xid, SqlTransactionId) VALUES (@key, CURRENT_TRANSACTION_ID())", key, tx);
            Assert.Throws<InvalidOperationException>(() => rm.RollbackTracked(xid));
            tx.Commit();
        }
        Assert.Throws<InvalidOperationException>(() => rm.RollbackTracked(xid));
        Assert.Equal(XaBranchOutcome.Unknown, XaBranchOutcomes.Read(cs, xid));
        Assert.Equal(0, session.ExecuteScalar<int>("SELECT COUNT(*) FROM dbo.XaBranchRegistration WHERE Xid=@key", key));
    }
}
