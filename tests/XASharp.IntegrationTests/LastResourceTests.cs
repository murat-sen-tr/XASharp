using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Dapper;
using Microsoft.Data.SqlClient;
using Npgsql;
using XASharp;
using XASharp.PostgreSql;
using XASharp.SqlServer;
using Xunit;

namespace XASharp.IntegrationTests;

public sealed class MixedDatabaseTheoryAttribute : TheoryAttribute
{
    public MixedDatabaseTheoryAttribute() => Skip = new MixedDatabaseFactAttribute().Skip;
}

/// <summary>One engine holds the caller's local transaction, the other joins as a prepared branch.</summary>
[Trait("Subject", "TransactionCoordinator")]
public sealed class LastResourceTests : IDisposable
{
    private readonly string directory = Directory.CreateTempSubdirectory("sqlxa-last-").FullName;
    private readonly Guid marker = Guid.NewGuid();
    private string Journal => Path.Combine(directory, "journal.db");
    public void Dispose() => Directory.Delete(directory, recursive: true);

    private static string Pg
    {
        get
        {
            var value = Environment.GetEnvironmentVariable("SQLCLIENT_XA_POSTGRES_CONNECTION")!;
            Assert.Equal("sqlclient_xa_test", new NpgsqlConnectionStringBuilder(value).Database);
            return value;
        }
    }

    [MixedDatabaseTheory, InlineData("sql"), InlineData("pg")]
    public void BothDatabasesCommitTogether(string last)
    {
        using var owner = Coordinator();
        using var tx = Begin(owner);
        EnlistWithWork(tx, last);
        WorkOnBranch(tx, Other(last));
        tx.Commit();
        AssertOutcome(owner, tx.Id, Decision.Commit);
    }

    [MixedDatabaseTheory, InlineData("sql"), InlineData("pg")]
    public void BranchThatCannotPrepareRollsBackTheLastResource(string last)
    {
        using var owner = Coordinator();
        using var tx = Begin(owner);
        EnlistWithWork(tx, last);
        WorkOnBranch(tx, Other(last));
        using (var lease = tx.Rent(Other(last))) Fail(lease.Connection, null, Other(last));
        Assert.Throws<InvalidOperationException>(tx.Commit);
        AssertOutcome(owner, tx.Id, Decision.Rollback);
    }

    // PostgreSQL answers COMMIT with a rollback tag, and no error, when an earlier statement failed.
    [MixedDatabaseTheory, InlineData("sql"), InlineData("pg")]
    public void SwallowedStatementFailureInTheLastResourceNeverCommitsTheBranch(string last)
    {
        using var owner = Coordinator();
        using var tx = Begin(owner);
        var local = EnlistWithWork(tx, last);
        WorkOnBranch(tx, Other(last));
        using (var lease = tx.Rent(last)) Fail(lease.Connection, local, last);
        Assert.ThrowsAny<Exception>(tx.Commit);
        Settle(owner, tx.Id);
        AssertOutcome(owner, tx.Id, Decision.Rollback);
    }

    // Raw SQL can end or nest the transaction without the provider object knowing. A marker written then would commit on its own.
    [MixedDatabaseTheory]
    [InlineData("sql", "ROLLBACK"), InlineData("sql", "ROLLBACK; BEGIN TRANSACTION"), InlineData("sql", "BEGIN TRANSACTION"), InlineData("pg", "ROLLBACK")]
    public void TransactionChangedByRawSqlCannotBeEnlisted(string last, string statement)
    {
        using var owner = Coordinator();
        using var tx = Begin(owner);
        using var connection = Connect(last);
        using var local = connection.BeginTransaction();
        Insert(connection, local, last);
        connection.Execute(statement, transaction: local);
        WorkOnBranch(tx, Other(last));
        Assert.ThrowsAny<Exception>(() => tx.EnlistLast(last, connection, local));
        tx.SetRollbackOnly("The last resource was refused.");
        Assert.ThrowsAny<Exception>(tx.Commit);
        connection.Dispose();
        Settle(owner, tx.Id);
        AssertOutcome(owner, tx.Id, Decision.Rollback);
    }

    // The provider's commit would only close the inner level. The server would undo the rest on disconnect.
    [MixedDatabaseFact]
    public void NestedTransactionLeftOpenOnSqlServerNeverCommitsTheBranch()
    {
        using var owner = Coordinator();
        using var tx = Begin(owner);
        var local = EnlistWithWork(tx, "sql");
        WorkOnBranch(tx, "pg");
        using (var lease = tx.Rent("sql")) lease.Connection.Execute("BEGIN TRANSACTION", transaction: local);
        Assert.ThrowsAny<Exception>(tx.Commit);
        Settle(owner, tx.Id);
        AssertOutcome(owner, tx.Id, Decision.Rollback);
    }

    [MixedDatabaseFact]
    public void EnlistmentDoesNotWaitForTheCallersOwnPool()
    {
        var pool = new SqlConnectionStringBuilder(BranchTests.ConnectionString)
            { Enlist = false, MaxPoolSize = 1, ConnectTimeout = 3, ApplicationName = $"pool-{marker:N}" }.ConnectionString;
        using var owner = new TransactionCoordinator(Journal, new IRecoverableResource[] { new SqlServerResource("sql", pool) });
        using var tx = Begin(owner);
        EnlistWithWork(tx, "sql", pool);
        tx.Commit();
        Assert.Equal(Decision.Commit, owner.GetStatus(tx.Id).Decision);
        Assert.Equal(1, Take("sql"));
    }

    [MixedDatabaseTheory]
    [InlineData("sql", true), InlineData("sql", false), InlineData("pg", true), InlineData("pg", false)]
    public async Task ConnectionLostDuringCommitIsDecidedByTheMarker(string last, bool commitReachesServer)
    {
        using var owner = Coordinator();
        using var tx = Begin(owner);
        await using var proxy = CommitProxy.For(last, last == "sql" ? BranchTests.ConnectionString : Pg);
        EnlistWithWork(tx, last, proxy.ConnectionString);
        WorkOnBranch(tx, Other(last));
        proxy.Arm(commitReachesServer); // The first request reads the marker. The second one is the commit.
        var error = Record.Exception(tx.Commit);
        Assert.True(proxy.Dropped);
        if (!commitReachesServer) Assert.NotNull(error);
        Settle(owner, tx.Id);
        AssertOutcome(owner, tx.Id, commitReachesServer ? Decision.Commit : Decision.Rollback);
    }

    [MixedDatabaseTheory]
    [InlineData("sql", true), InlineData("sql", false), InlineData("pg", true), InlineData("pg", false)]
    public void LockedMarkerStaysUndecidedUntilTheLocalTransactionEnds(string last, bool commit)
    {
        var id = new BranchId(Guid.NewGuid(), Guid.NewGuid());
        var resource = Resource(last);
        using var connection = Connect(last);
        using var local = connection.BeginTransaction();
        resource.Attach(id, connection, local);
        Assert.ThrowsAny<Exception>(() => resource.Confirm(id));
        if (commit) resource.Commit(id, connection, local);
        else local.Rollback();
        Assert.Equal(commit ? Decision.Commit : Decision.Rollback, Poll(() => resource.Confirm(id)));
        Assert.Equal(commit ? Decision.Commit : Decision.Rollback, Poll(() => resource.Confirm(id)));
    }

    [MixedDatabaseTheory, InlineData("sql"), InlineData("pg")]
    public void UnreachableDatabaseIsNotADecision(string last)
    {
        ILastResource resource = last == "sql"
            ? new SqlServerResource("sql", new SqlConnectionStringBuilder(BranchTests.ConnectionString) { DataSource = "tcp:127.0.0.1,1", ConnectTimeout = 2 }.ConnectionString)
            : new PostgresResource("pg", new NpgsqlConnectionStringBuilder(Pg) { Host = "127.0.0.1", Port = 1, Timeout = 2 }.ConnectionString);
        Assert.ThrowsAny<DbException>(() => resource.Confirm(new(Guid.NewGuid(), Guid.NewGuid())));
    }

    [MixedDatabaseTheory, InlineData("sql"), InlineData("pg")]
    public void ConfirmedRollbackFencesALateAttach(string last)
    {
        var id = new BranchId(Guid.NewGuid(), Guid.NewGuid());
        var resource = Resource(last);
        Assert.Equal(Decision.Rollback, Poll(() => resource.Confirm(id)));
        using (var connection = Connect(last))
        using (var local = connection.BeginTransaction())
        {
            Insert(connection, local, last);
            Assert.ThrowsAny<DbException>(() => resource.Attach(id, connection, local));
            Assert.ThrowsAny<Exception>(() => resource.Commit(id, connection, local));
        }
        Assert.Equal(Decision.Rollback, Poll(() => resource.Confirm(id)));
        Assert.Equal(0, Take(last));
    }

    // Rolling back a prepared branch removes its marker too. A delayed copy of the request must not prepare it again.
    [MixedDatabaseTheory, InlineData("sql"), InlineData("pg")]
    public void RolledBackPreparedBranchFencesALateStart(string engine)
    {
        var id = new BranchId(Guid.NewGuid(), Guid.NewGuid());
        var resource = (ITransactionResource)Resource(engine);
        using (var branch = resource.Start(id, TimeSpan.FromSeconds(30)))
        {
            Insert(branch.Connection, null, engine);
            Assert.Equal(PrepareVote.Prepared, branch.Prepare());
        }
        resource.Resolve(id, Decision.Rollback);
        Assert.ThrowsAny<Exception>(() => resource.Start(id, TimeSpan.FromSeconds(30)).Dispose());
        resource.Resolve(id, Decision.Rollback);
        Assert.Equal(0, Take(engine));
    }

    [MixedDatabaseTheory, InlineData("sql"), InlineData("pg")]
    public void ConnectionToAnotherDatabaseIsRefused(string last)
    {
        using DbConnection connection = last == "sql"
            ? new SqlConnection(new SqlConnectionStringBuilder(BranchTests.ConnectionString) { InitialCatalog = "master" }.ConnectionString)
            : new NpgsqlConnection(new NpgsqlConnectionStringBuilder(Pg) { Database = "postgres" }.ConnectionString);
        connection.Open();
        using var local = connection.BeginTransaction();
        Assert.Throws<ArgumentException>(() => Resource(last).Attach(new(Guid.NewGuid(), Guid.NewGuid()), connection, local));
    }

    // An acknowledged commit that the server could still lose would leave the other participants committed alone.
    [MixedDatabaseFact]
    public void PostgresCommitIsDurableEvenIfTheSessionTurnedSynchronousCommitOff()
    {
        var resource = Resource("pg");
        using var connection = Connect("pg");
        connection.Execute("SET synchronous_commit=off");
        using var local = connection.BeginTransaction();
        var id = new BranchId(Guid.NewGuid(), Guid.NewGuid());
        resource.Attach(id, connection, local);
        var observed = new ObservedTransaction(local);
        resource.Commit(id, connection, observed);
        Assert.Equal("on", observed.SynchronousCommit);
        Assert.Equal(Decision.Commit, resource.Confirm(id));
    }

    [MixedDatabaseTheory]
    [InlineData("sql", "before-prepare", false), InlineData("pg", "before-prepare", false)]
    [InlineData("sql", "prepared", false), InlineData("pg", "prepared", false)]
    [InlineData("sql", "committed", true), InlineData("pg", "committed", true)]
    [InlineData("sql", "decided", true), InlineData("pg", "decided", true)]
    public async Task KilledOwnerRecoversToTheLastResourcesOutcome(string last, string checkpoint, bool commit)
    {
        var (exitCode, output) = await RunSample("write-last", Journal, marker.ToString(), last, checkpoint);
        Assert.Contains($"Crash checkpoint {checkpoint}", output);
        Assert.NotEqual(0, exitCode);
        var id = Guid.Parse(output.Split('\n').Single(line => line.StartsWith("Transaction "))[12..].Trim());
        using (var owner = Coordinator())
        {
            var before = owner.GetStatus(id);
            Assert.Equal(checkpoint == "decided" ? Decision.Commit : (Decision?)null, before.Decision);
            Assert.Equal(last, Assert.Single(before.Participants, p => p.LastResource).Resource);
        }

        // Recover with the command that the documentation gives to operators.
        for (int attempt = 0; (await RunSample("recover", Journal)).ExitCode != 0; attempt++)
        {
            Assert.True(attempt < 20, "The recovery command did not complete the transaction.");
            await Task.Delay(500);
        }
        using var recovered = Coordinator();
        AssertOutcome(recovered, id, commit ? Decision.Commit : Decision.Rollback);
    }

    internal static async Task<(int ExitCode, string Output)> RunSample(params string[] arguments)
    {
        var start = new ProcessStartInfo("dotnet") { UseShellExecute = false, RedirectStandardOutput = true };
        foreach (var argument in arguments.Prepend(Path.Combine(AppContext.BaseDirectory, "XASharp.Samples.CrashRecovery.dll")))
            start.ArgumentList.Add(argument);
        using var child = Process.Start(start)!;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var output = await child.StandardOutput.ReadToEndAsync(deadline.Token);
        await child.WaitForExitAsync(deadline.Token);
        return (child.ExitCode, output);
    }

    private static string Other(string engine) => engine == "sql" ? "pg" : "sql";
    private static ILastResource Resource(string engine) => engine == "sql"
        ? new SqlServerResource("sql", BranchTests.ConnectionString) : new PostgresResource("pg", Pg);
    private TransactionCoordinator Coordinator() => new(Journal, new IRecoverableResource[] { Resource("sql"), Resource("pg") });
    private static ManagedTransaction Begin(TransactionCoordinator owner) =>
        owner.Begin(Guid.NewGuid(), TimeSpan.FromMinutes(1), IsolationLevel.ReadCommitted);

    private static DbConnection Connect(string engine, string? connectionString = null)
    {
        DbConnection connection = engine == "sql"
            ? new SqlConnection(connectionString ?? BranchTests.ConnectionString) : new NpgsqlConnection(connectionString ?? Pg);
        connection.Open();
        return connection;
    }

    private DbTransaction EnlistWithWork(ManagedTransaction tx, string engine, string? connectionString = null)
    {
        var connection = Connect(engine, connectionString);
        var local = connection.BeginTransaction();
        Insert(connection, local, engine);
        tx.EnlistLast(engine, connection, local);
        return local;
    }

    private void WorkOnBranch(ManagedTransaction tx, string engine)
    {
        using var lease = tx.Rent(engine);
        Insert(lease.Connection, null, engine);
    }

    private void Insert(DbConnection connection, DbTransaction? local, string engine) => Assert.Equal(1, connection.Execute(
        engine == "sql" ? "INSERT dbo.SqlClientXaProbe (Id) VALUES (@marker)" : "INSERT INTO public.sqlclient_xa_probe(id) VALUES (@marker)",
        new { marker }, local));

    private static void Fail(DbConnection connection, DbTransaction? local, string engine) => Assert.ThrowsAny<DbException>(() =>
        connection.Execute(engine == "sql" ? "SET XACT_ABORT ON; SELECT 1/0;" : "SELECT 1/0", transaction: local));

    private int Take(string engine)
    {
        using var connection = Connect(engine);
        return connection.Execute(engine == "sql" ? "DELETE dbo.SqlClientXaProbe WHERE Id=@marker" : "DELETE FROM public.sqlclient_xa_probe WHERE id=@marker", new { marker });
    }

    private void AssertOutcome(TransactionCoordinator owner, Guid id, Decision expected)
    {
        var status = owner.GetStatus(id);
        Assert.Equal(expected, status.Decision);
        Assert.True(status.Complete);
        Assert.Empty(owner.RecoverPending());
        int rows = expected == Decision.Commit ? 1 : 0;
        Assert.Equal((rows, rows), (Take("sql"), Take("pg")));
    }

    // The server can take a moment to notice a dead client and release the marker or the unprepared branch.
    private static void Settle(TransactionCoordinator owner, Guid id)
    {
        var elapsed = Stopwatch.StartNew();
        while (!owner.GetStatus(id).Complete)
        {
            var result = Assert.Single(owner.RecoverPending());
            if (result.Status.Complete) return;
            Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(60), string.Join(Environment.NewLine, result.Errors));
            Thread.Sleep(250);
        }
    }

    // SQL Server reads outcomes without waiting, so an unrelated key-range lock can make one attempt inconclusive.
    private static Decision Poll(Func<Decision> confirm)
    {
        for (int attempt = 0; ; attempt++)
        {
            try { return confirm(); }
            catch (InvalidOperationException) when (attempt < 50) { Thread.Sleep(100); }
        }
    }

    private sealed class ObservedTransaction(DbTransaction inner) : DbTransaction
    {
        public string? SynchronousCommit;
        public override IsolationLevel IsolationLevel => inner.IsolationLevel;
        protected override DbConnection? DbConnection => inner.Connection;
        public override void Rollback() => inner.Rollback();
        public override void Commit()
        {
            SynchronousCommit = inner.Connection!.ExecuteScalar<string>("SHOW synchronous_commit");
            inner.Commit();
        }
    }

    // Relays one session. Once armed it drops the connection at the second request, either before the server
    // receives it or after the server has answered. Works on the byte stream, so TLS stays intact.
    private sealed class CommitProxy : IAsyncDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource stop = new();
        private readonly Lock turn = new();
        private Task relay = Task.CompletedTask;
        private bool armed, forward, answered;
        private int requests;
        public volatile bool Dropped;
        public string ConnectionString { get; private set; } = "";

        public static CommitProxy For(string engine, string connectionString)
        {
            var proxy = new CommitProxy();
            proxy.listener.Start();
            int port = ((IPEndPoint)proxy.listener.LocalEndpoint).Port;
            if (engine == "sql")
            {
                var settings = new SqlConnectionStringBuilder(connectionString) { Pooling = false, ConnectRetryCount = 0, MultipleActiveResultSets = false };
                var endpoint = settings.DataSource.Replace("tcp:", "", StringComparison.OrdinalIgnoreCase).Split(',');
                proxy.relay = proxy.Relay(endpoint[0], int.Parse(endpoint[1]));
                if (string.IsNullOrEmpty(settings.HostNameInCertificate)) settings.HostNameInCertificate = endpoint[0];
                settings.DataSource = $"tcp:127.0.0.1,{port}";
                proxy.ConnectionString = settings.ConnectionString;
            }
            else
            {
                var settings = new NpgsqlConnectionStringBuilder(connectionString) { Pooling = false };
                proxy.relay = proxy.Relay(settings.Host!, settings.Port);
                (settings.Host, settings.Port) = ("127.0.0.1", port);
                proxy.ConnectionString = settings.ConnectionString;
            }
            return proxy;
        }

        public void Arm(bool commitReachesServer)
        {
            lock (turn) (armed, forward, answered, requests) = (true, commitReachesServer, true, 0);
        }

        private async Task Relay(string host, int port)
        {
            using var client = await listener.AcceptTcpClientAsync(stop.Token);
            using var server = new TcpClient();
            await server.ConnectAsync(host, port, stop.Token);
            client.NoDelay = server.NoDelay = true;
            var pumps = new[] { Pump(client.GetStream(), server.GetStream(), request: true), Pump(server.GetStream(), client.GetStream(), request: false) };
            await Task.WhenAny(pumps);
            client.Close();
            server.Close();
            try { await Task.WhenAll(pumps); }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException) { }
        }

        private async Task Pump(NetworkStream from, NetworkStream to, bool request)
        {
            var buffer = new byte[16384];
            int length;
            while ((length = await from.ReadAsync(buffer, stop.Token)) > 0)
            {
                lock (turn)
                {
                    if (request && answered) { answered = false; requests++; }
                    else if (!request) answered = true;
                    if (armed && requests == 2 && request != forward) { Dropped = true; return; }
                }
                await to.WriteAsync(buffer.AsMemory(0, length), stop.Token);
            }
        }

        public async ValueTask DisposeAsync()
        {
            await stop.CancelAsync();
            listener.Stop();
            try { await relay; }
            catch (OperationCanceledException) { }
            stop.Dispose();
        }
    }
}
