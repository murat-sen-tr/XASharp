using System.Net;
using System.Net.Sockets;
using System.Reflection;
using Dapper;
using Microsoft.Data.SqlClient;
using XASharp.SqlServer;
using XASharp.SqlServer.Xa;
using Xunit;

namespace XASharp.IntegrationTests;

// Every physical session of a test crosses its own loopback proxy, so the proxy's accept count is
// the number of logins the test caused. No server-wide permission is needed to observe reuse.
public sealed class SessionPoolTests
{
    private const string Insert = "INSERT dbo.SqlClientXaProbe (Id) VALUES (@id)";

    [FaultFact]
    public async Task ControlAndObserverSessionsAreReusedButDataSessionsAreNot()
    {
        await using var proxy = new SessionProxy(out var cs);
        var resource = new SqlServerResource("sql", cs);
        void Round()
        {
            resource.Forget(Commit(resource));
            var rolledBack = Rollback(resource);
            Assert.Equal(Decision.Rollback, Settle(() => resource.Confirm(rolledBack)));
            CommitLastResource(resource, cs);
        }
        Round();
        // Two branches per round open one data session each. Control and observer sessions come back from their pools.
        Assert.Equal(6, proxy.Logins(() => { Round(); Round(); Round(); }));
    }

    [FaultFact]
    public async Task ControlSessionInAnUnknownStateIsNotReused()
    {
        await using var proxy = new SessionProxy(out var cs);
        void Scan() { using var rm = XaResource.Open(cs); rm.Recover(); }
        Scan();
        Assert.Equal(0, proxy.Logins(Scan));

        // XAER_NOTA answers for the XID. The batch completed and the session holds no association.
        Assert.Equal(0, proxy.Logins(() =>
        {
            using var rm = XaResource.Open(cs);
            Assert.Equal(-4, Assert.Throws<XaException>(() => rm.Commit(XaXid.Create())).Status);
        }));
        Assert.Equal(0, proxy.Logins(Scan));

        // A branch disposed without End.
        var unfinished = XaXid.Create();
        Assert.Equal(1, proxy.Logins(() =>
        {
            var rm = XaResource.Open(cs);
            rm.Start(unfinished, timeoutSeconds: 5).Execute(Insert, new { id = Guid.NewGuid() });
            rm.Dispose();
        }));
        Assert.Equal(1, proxy.Logins(Scan));
        Assert.Equal(0, proxy.Logins(Scan));

        // An XA call whose reply never arrives.
        var lost = XaXid.Create();
        using (var rm = XaResource.Open(cs))
        {
            rm.Start(lost);
            rm.End();
            proxy.DropNextReply();
            Assert.ThrowsAny<SqlException>(() => rm.Recover());
        }
        Assert.Equal(1, proxy.Logins(Scan));
        Assert.Equal(0, proxy.Logins(Scan));

        // A healthy session answers with an XA error other than XAER_NOTA.
        var duplicate = XaXid.Create();
        using (var owner = XaResource.Open(cs))
        {
            owner.Start(duplicate);
            owner.End(success: false);
            using (var other = XaResource.Open(cs))
            {
                var status = Assert.Throws<XaException>(() => other.Start(duplicate)).Status;
                Assert.True(status != -4, $"XA start of a duplicate XID returned {status}.");
            }
            owner.Rollback(duplicate);
        }
        Assert.Equal(1, proxy.Logins(Scan));
        Assert.Equal(0, proxy.Logins(Scan));

        // End fails after the data session was cut, although the control session itself is healthy.
        var expired = XaXid.Create();
        using (var rm = XaResource.Open(cs))
        {
            rm.Start(expired).Execute(Insert, new { id = Guid.NewGuid() });
            proxy.DropNewest();
            Thread.Sleep(500);
            Assert.ThrowsAny<SqlException>(() => rm.End());
        }
        Assert.Equal(1, proxy.Logins(Scan));
        Assert.Equal(0, proxy.Logins(Scan));

        // A call that times out on a session that stays connected: only the client gave up on the reply.
        var slow = new SqlConnectionStringBuilder(cs) { CommandTimeout = 1 }.ConnectionString;
        void SlowScan() { using var rm = XaResource.Open(slow); rm.Recover(); }
        SlowScan();
        Assert.Equal(0, proxy.Logins(SlowScan));
        using (var rm = XaResource.Open(slow))
        {
            proxy.DelayNextReply();
            Assert.Equal(-2, Assert.Throws<SqlException>(() => rm.Recover()).Number);
        }
        Assert.Equal(1, proxy.Logins(SlowScan));
        Assert.Equal(0, proxy.Logins(SlowScan));

        // Registration fails after the branch has expired, so the cleanup inside StartTracked fails too.
        var unregistered = XaXid.Create();
        using (var holder = new SqlConnection(BranchTests.ConnectionString))
        {
            holder.Open();
            using var lockRow = holder.BeginTransaction();
            holder.Execute("INSERT dbo.XaBranchRegistration (Xid, SqlTransactionId) VALUES (@xid, 1)", new { xid = unregistered.ToString() }, lockRow);
            var impatient = new SqlConnectionStringBuilder(cs) { CommandTimeout = 6 }.ConnectionString;
            void ImpatientScan() { using var rm = XaResource.Open(impatient); rm.Recover(); }
            using (var rm = XaResource.Open(impatient))
                Assert.Throws<AggregateException>(() => rm.StartTracked(unregistered, out _, timeoutSeconds: 2));
            Assert.Equal(1, proxy.Logins(ImpatientScan));
            Assert.Equal(0, proxy.Logins(ImpatientScan));
        }

        using var cleanup = XaResource.Open(BranchTests.ConnectionString);
        foreach (var xid in new[] { unfinished, lost, expired, unregistered })
            try { cleanup.Rollback(xid); } catch (XaException) { /* Already rolled back by its timeout. */ }
    }

    [FaultFact]
    public async Task ObserverSessionCarriesNoSettingsAndAnInterruptedForgetLeavesNothingBehind()
    {
        await using var proxy = new SessionProxy(out var cs);
        var resource = new SqlServerResource("sql", cs);
        var done = Commit(resource);

        // Read stops at a held lock under LOCK_TIMEOUT 0. Forget runs under LOCK_TIMEOUT 2000 and XACT_ABORT ON.
        var held = XaXid.Create();
        using (var holder = new SqlConnection(BranchTests.ConnectionString))
        {
            holder.Open();
            using var lockRow = holder.BeginTransaction();
            holder.Execute("INSERT dbo.XaBranchRegistration (Xid, SqlTransactionId) VALUES (@xid, 1)", new { xid = held.ToString() }, lockRow);
            Assert.Equal(0, proxy.Logins(() => Assert.Equal(XaBranchOutcome.Unknown, XaBranchOutcomes.Read(cs, held))));
        }
        Assert.Equal(0, proxy.Logins(() => resource.Forget(done)));

        // Take the same physical observer session and look at what it carries.
        var observerPool = (string)typeof(XaResource).GetMethod("PooledConnectionString", BindingFlags.NonPublic | BindingFlags.Static)!
            .Invoke(null, [cs, "observer"])!;
        Assert.Equal(0, proxy.Logins(() =>
        {
            using var next = new SqlConnection(observerPool);
            next.Open();
            var state = next.QuerySingle<(int LockTimeout, int XactAbort, int TranCount)>(
                "SELECT @@LOCK_TIMEOUT, @@OPTIONS & 16384, @@TRANCOUNT");
            Assert.Equal((-1, 0, 0), state);
        }));

        // Block Forget's second delete. Its first delete must not survive in a pooled session.
        var stuck = Commit(resource);
        var key = new { xid = Xid(stuck).ToString() };
        using (var holder = new SqlConnection(BranchTests.ConnectionString))
        {
            holder.Open();
            using var lockRow = holder.BeginTransaction();
            holder.Execute("SELECT Xid FROM dbo.XaBranchRegistration WITH (UPDLOCK, HOLDLOCK) WHERE Xid = @xid", key, lockRow);
            Assert.Equal(1222, Assert.Throws<SqlException>(() => resource.Forget(stuck)).Number);
            using var probe = new SqlConnection(BranchTests.ConnectionString);
            Assert.Equal(1, probe.ExecuteScalar<int>(
                "SET LOCK_TIMEOUT 0; SELECT COUNT(*) FROM dbo.XaBranchCommit WITH (READCOMMITTEDLOCK) WHERE Xid = @xid", key));
        }
        Assert.Equal(1, proxy.Logins(() => resource.Forget(stuck)));
        Assert.Equal(XaBranchOutcome.Unknown, XaBranchOutcomes.Read(BranchTests.ConnectionString, Xid(stuck)));
    }

    [FaultFact]
    public async Task DeadPooledSessionsAreReplacedAndAFailedCallDecidesNothing()
    {
        await using var proxy = new SessionProxy(out var cs);
        var resource = new SqlServerResource("sql", cs);
        var committed = Commit(resource);
        var rolledBack = Rollback(resource);

        // Right after a KILL the pool can still hand out a dead session: the call fails and decides nothing.
        proxy.DropAll();
        try { Assert.Equal(XaBranchOutcome.Committed, XaBranchOutcomes.Read(cs, Xid(committed))); }
        catch (SqlException) { }
        Assert.Equal(XaBranchOutcome.Committed, XaBranchOutcomes.Read(cs, Xid(committed)));
        try { Assert.Equal(Decision.Rollback, Settle(() => resource.Confirm(rolledBack))); }
        catch (SqlException) { }
        Assert.Equal(Decision.Rollback, Settle(() => resource.Confirm(rolledBack)));

        // Server-side KILL of every idle session. SqlClient checks a pooled session's socket on checkout
        // once 5 ms have passed since its last I/O, so let the sessions be idle first.
        proxy.DropAll();
        Thread.Sleep(200);
        Assert.Equal(3, proxy.Logins(() => resource.Forget(Commit(resource))));
        Assert.Equal(XaBranchOutcome.Committed, XaBranchOutcomes.Read(cs, Xid(committed)));

        // A session that dies in use fails the call instead of answering.
        proxy.DropNextReply();
        Assert.ThrowsAny<SqlException>(() => XaBranchOutcomes.Read(cs, Xid(committed)));
        Assert.Equal(XaBranchOutcome.Committed, XaBranchOutcomes.Read(cs, Xid(committed)));
        proxy.DropNextReply();
        Assert.ThrowsAny<SqlException>(() => resource.Confirm(rolledBack));
        Assert.Equal(Decision.Rollback, Settle(() => resource.Confirm(rolledBack)));
        proxy.DropNextReply();
        Assert.ThrowsAny<SqlException>(() => resource.Resolve(committed, Decision.Commit));
        resource.Resolve(committed, Decision.Commit);
    }

    [FaultFact]
    public async Task FailedLoginDoesNotBlockTheNextAttempt()
    {
        await using var proxy = new SessionProxy(out var cs);
        void Scan() { using var rm = XaResource.Open(cs); rm.Recover(); }
        proxy.Refuse = true;
        Assert.ThrowsAny<SqlException>(Scan);
        proxy.Refuse = false;
        // SqlClient's default blocking period would replay the failure for 5 s without trying the server.
        Assert.Equal(1, proxy.Logins(Scan));
    }

    [FaultFact]
    public async Task ConcurrentBranchesDoNotQueueForEachOthersLogins()
    {
        await using var proxy = new SessionProxy(out var cs);
        void Scan() { using var rm = XaResource.Open(cs); rm.Recover(); }
        var login = proxy.HoldLogins();
        int logins = proxy.Logins(() =>
        {
            var scans = Enumerable.Range(0, 4).Select(_ => Task.Factory.StartNew(Scan, TaskCreationOptions.LongRunning)).ToArray();
            // SqlClient opens the sessions of one pool one after another. All four must reach the server while none is let in.
            proxy.WaitForLogins(4);
            login.SetResult();
            Task.WaitAll(scans);
        });
        Assert.Equal(4, logins);
        // The pool kept one session, and a single caller still reuses it.
        Assert.Equal(0, proxy.Logins(Scan));
    }

    // An unrelated key-range lock, such as a concurrent purge, can postpone one outcome read.
    // A retry reuses the pooled sessions, so it does not change the login count.
    private static T Settle<T>(Func<T> read)
    {
        for (int attempt = 0; ; attempt++)
        {
            try { return read(); }
            catch (InvalidOperationException) when (attempt < 50) { Thread.Sleep(100); }
        }
    }

    private static XaXid Xid(BranchId id) => new(0x53515841, id.GlobalId.ToByteArray(), id.Qualifier.ToByteArray());

    private static BranchId Commit(SqlServerResource resource)
    {
        var id = new BranchId(Guid.NewGuid(), Guid.NewGuid());
        using (var branch = resource.Start(id, TimeSpan.FromMinutes(1)))
        {
            branch.Connection.Execute(Insert, new { id = Guid.NewGuid() });
            Assert.Equal(PrepareVote.Prepared, branch.Prepare());
        }
        resource.Resolve(id, Decision.Commit);
        return id;
    }

    private static BranchId Rollback(SqlServerResource resource)
    {
        var id = new BranchId(Guid.NewGuid(), Guid.NewGuid());
        using (var branch = resource.Start(id, TimeSpan.FromMinutes(1)))
        {
            branch.Connection.Execute(Insert, new { id = Guid.NewGuid() });
            branch.EndForRollback();
        }
        Settle(() => { resource.Resolve(id, Decision.Rollback); return 0; });
        return id;
    }

    private static void CommitLastResource(SqlServerResource resource, string cs)
    {
        var id = new BranchId(Guid.NewGuid(), Guid.NewGuid());
        using var connection = new SqlConnection(cs);
        connection.Open();
        using var transaction = connection.BeginTransaction();
        connection.Execute(Insert, new { id = Guid.NewGuid() }, transaction);
        resource.Attach(id, connection, transaction);
        resource.Commit(id, connection, transaction);
        resource.Forget(id);
    }

    // Relays TDS between SqlClient and the test instance. It counts accepted sessions and can close them
    // like a server-side KILL, refuse them like a server that is down, or drop one reply.
    private sealed class SessionProxy : IAsyncDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource stop = new();
        private readonly List<TcpClient> open = [];
        private readonly Task accept;
        private volatile TaskCompletionSource? hold;
        private int accepted;
        private int dropReply;
        private int delayReply;

        public SessionProxy(out string connectionString)
        {
            var settings = new SqlConnectionStringBuilder(BranchTests.ConnectionString);
            var server = settings.DataSource;
            if (server.StartsWith("tcp:", StringComparison.OrdinalIgnoreCase)) server = server[4..];
            var endpoint = server.Split(',');
            if (endpoint.Length != 2 || !int.TryParse(endpoint[1], out var port))
                throw new InvalidOperationException("The session proxy requires Server=tcp:host,port.");
            listener.Start();
            settings.DataSource = $"tcp:127.0.0.1,{((IPEndPoint)listener.LocalEndpoint).Port}";
            if (string.IsNullOrEmpty(settings.HostNameInCertificate)) settings.HostNameInCertificate = endpoint[0];
            connectionString = settings.ConnectionString;
            accept = Accept(endpoint[0], port);
        }

        public volatile bool Refuse;

        public int Logins(Action action)
        {
            int before = Volatile.Read(ref accepted);
            action();
            return Volatile.Read(ref accepted) - before;
        }

        public TaskCompletionSource HoldLogins() => hold = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void WaitForLogins(int count)
        {
            int seen = 0;
            if (!SpinWait.SpinUntil(() => (seen = Volatile.Read(ref accepted)) >= count, 3000))
            {
                hold!.SetResult();
                Assert.Fail($"{seen} of {count} concurrent logins reached the server.");
            }
        }

        public void DropNextReply() => Volatile.Write(ref dropReply, 1);

        public void DelayNextReply() => Volatile.Write(ref delayReply, 1);

        public void DropNewest()
        {
            lock (open) { open[^1].Close(); open[^2].Close(); }
        }

        public void DropAll()
        {
            lock (open) { foreach (var socket in open) socket.Close(); open.Clear(); }
        }

        private async Task Accept(string host, int port)
        {
            try
            {
                while (true)
                {
                    var client = await listener.AcceptTcpClientAsync(stop.Token);
                    if (Refuse) { client.Close(); continue; }
                    Interlocked.Increment(ref accepted);
                    _ = Relay(client, host, port);
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException) { }
        }

        private async Task Relay(TcpClient client, string host, int port)
        {
            using var server = new TcpClient();
            lock (open) { open.Add(client); open.Add(server); }
            try
            {
                if (hold is { } held) await held.Task.WaitAsync(stop.Token);
                await server.ConnectAsync(host, port, stop.Token);
                var request = client.GetStream().CopyToAsync(server.GetStream(), stop.Token);
                var response = ForwardReplies(server.GetStream(), client.GetStream());
                await Task.WhenAny(request, response);
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException or SocketException) { }
            finally
            {
                client.Close();
                server.Close();
                lock (open) { open.Remove(client); open.Remove(server); }
            }
        }

        private async Task ForwardReplies(NetworkStream from, NetworkStream to)
        {
            var buffer = new byte[16384];
            int length;
            while ((length = await from.ReadAsync(buffer, stop.Token)) > 0)
            {
                if (Interlocked.Exchange(ref dropReply, 0) == 1) return;
                if (Interlocked.Exchange(ref delayReply, 0) == 1) await Task.Delay(2500, stop.Token);
                await to.WriteAsync(buffer.AsMemory(0, length), stop.Token);
            }
        }

        public async ValueTask DisposeAsync()
        {
            await stop.CancelAsync();
            listener.Stop();
            DropAll();
            await accept;
            stop.Dispose();
        }
    }
}
