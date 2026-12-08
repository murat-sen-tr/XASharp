using System.Net;
using System.Net.Sockets;
using Dapper;
using Microsoft.Data.SqlClient;
using XASharp.SqlServer.Xa;
using Xunit;

namespace XASharp.IntegrationTests;

public sealed class FaultFactAttribute : XaFactAttribute
{
    public FaultFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("SQLCLIENT_XA_FAULT_TESTS") != "1")
            Skip = "Set SQLCLIENT_XA_FAULT_TESTS=1 with an explicit TCP host,port for the dedicated test instance.";
    }
}

public sealed class LostReplyTests
{
    [FaultFact]
    public Task LostPrepareReplyLeavesRecoverableBranch() => DropReply(duringCommit: false);

    [FaultFact]
    public Task LostCommitReplyCanHideCommittedWork() => DropReply(duringCommit: true);

    [FaultFact]
    public Task RegisteredBranchCanBeVerifiedAfterLostCommitReply() => DropReply(duringCommit: true, tracked: true);

    [FaultFact]
    public Task RegisteredBranchRemainsUnknownUntilPreparedWorkRollsBack() => DropReply(duringCommit: false, tracked: true);

    private static async Task DropReply(bool duringCommit, bool tracked = false)
    {
        var cs = BranchTests.ConnectionString;
        var xid = XaXid.Create();
        var id = Guid.NewGuid();
        long transactionId = 0;
        using (var writer = XaResource.Open(cs))
        {
            SqlConnection data;
            if (tracked)
            {
                Assert.Equal(XaBranchOutcome.Unknown, XaBranchOutcomes.Read(cs, xid));
                data = writer.StartTracked(xid, out transactionId);
                Assert.Equal(transactionId, data.ExecuteScalar<long>("SELECT CURRENT_TRANSACTION_ID()"));
                using var independent = new SqlConnection(cs);
                var registrationId = independent.QuerySingle<long>(
                    "SELECT SqlTransactionId FROM dbo.XaBranchRegistration WHERE Xid = @key", new { key = xid.ToString() });
                Assert.Equal(transactionId, registrationId);
                Assert.Equal(XaBranchOutcome.Unknown, XaBranchOutcomes.Read(cs, transactionId));
                Assert.Equal(XaBranchOutcome.Unknown, XaBranchOutcomes.Read(cs, xid));
            }
            else data = writer.Start(xid);
            data.Execute("INSERT dbo.SqlClientXaProbe (Id) VALUES (@id)", new { id });
            Assert.Equal(XaVote.Ok, writer.End());
            if (duringCommit) Assert.Equal(XaVote.Ok, writer.Prepare(xid));
        }

        var settings = new SqlConnectionStringBuilder(cs);
        var server = settings.DataSource;
        if (server.StartsWith("tcp:", StringComparison.OrdinalIgnoreCase)) server = server[4..];
        var endpoint = server.Split(',');
        if (endpoint.Length != 2 || !int.TryParse(endpoint[1], out var port))
            throw new InvalidOperationException("The fault probe requires Server=tcp:host,port.");
        await using var proxy = new ControlReplyProxy(endpoint[0], port);
        settings.DataSource = $"tcp:127.0.0.1,{proxy.Port}";
        if (string.IsNullOrEmpty(settings.HostNameInCertificate)) settings.HostNameInCertificate = endpoint[0];
        using (var control = XaResource.Open(settings.ConnectionString))
        {
            proxy.Arm();
            Assert.Throws<SqlException>(() =>
            {
                if (duringCommit) control.Commit(xid);
                else control.Prepare(xid);
            });
            Assert.True(proxy.DroppedReply);
        }

        using var reconciler = XaResource.Open(cs);
        if (duringCommit) Assert.DoesNotContain(xid, reconciler.Recover());
        else
        {
            Assert.Contains(xid, reconciler.Recover());
            if (tracked)
            {
                Assert.Equal(XaBranchOutcome.Unknown, XaBranchOutcomes.Read(cs, transactionId));
                Assert.Equal(XaBranchOutcome.Unknown, XaBranchOutcomes.Read(cs, xid));
            }
            reconciler.Rollback(xid);
        }
        if (tracked)
        {
            var expected = duringCommit ? XaBranchOutcome.Committed : XaBranchOutcome.RolledBack;
            Assert.Equal(expected, XaBranchOutcomes.Read(cs, transactionId));
            Assert.Equal(expected, XaBranchOutcomes.Read(cs, xid));
        }
        using var observer = new SqlConnection(cs);
        Assert.Equal(duringCommit ? 1 : 0, observer.Execute("DELETE dbo.SqlClientXaProbe WHERE Id = @id", new { id }));
    }

    // One control session on loopback. Pass through login and initialization, then close the
    // sockets on the first server bytes after arming. The encrypted reply never reaches SqlClient.
    private sealed class ControlReplyProxy : IAsyncDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource stop = new();
        private readonly Task relay;
        private volatile bool armed;
        private volatile bool dropped;
        public bool DroppedReply => dropped;
        public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;
        public void Arm() => armed = true;

        public ControlReplyProxy(string host, int port)
        {
            listener.Start();
            relay = Relay(host, port);
        }

        private async Task Relay(string host, int port)
        {
            using var client = await listener.AcceptTcpClientAsync(stop.Token);
            using var server = new TcpClient();
            await server.ConnectAsync(host, port, stop.Token);
            var inbound = client.GetStream();
            var outbound = server.GetStream();
            var request = inbound.CopyToAsync(outbound, stop.Token);
            var response = ForwardReplies(outbound, inbound);
            await Task.WhenAny(request, response);
            await stop.CancelAsync();
            client.Close();
            server.Close();
            try { await Task.WhenAll(request, response); }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException) { }
        }

        private async Task ForwardReplies(NetworkStream from, NetworkStream to)
        {
            var buffer = new byte[16384];
            int length;
            while ((length = await from.ReadAsync(buffer, stop.Token)) > 0)
            {
                if (armed) { dropped = true; return; }
                await to.WriteAsync(buffer.AsMemory(0, length), stop.Token);
            }
        }

        public async ValueTask DisposeAsync()
        {
            await stop.CancelAsync();
            listener.Stop();
            try { await relay; }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            finally { stop.Dispose(); }
        }
    }
}
