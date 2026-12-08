using System.Diagnostics;
using Dapper;
using Microsoft.Data.SqlClient;
using XASharp.SqlServer.Xa;
using Xunit;

namespace XASharp.IntegrationTests;

public sealed class RestartFactAttribute : XaFactAttribute
{
    public RestartFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("SQLCLIENT_XA_RESTART_CONTAINER")))
            Skip = "Explicitly select the disposable SQL Server container to restart.";
    }
}

[CollectionDefinition("Exclusive SQL Server restart", DisableParallelization = true)]
public sealed class RestartCollection { }

[Collection("Exclusive SQL Server restart")]
public sealed class RestartTests
{
    [RestartFact]
    public async Task PreparedBranchSurvivesServerRestart()
    {
        var cs = new SqlConnectionStringBuilder(BranchTests.ConnectionString)
        {
            Pooling = false, ConnectRetryCount = 0, ConnectTimeout = 3
        }.ConnectionString;
        var container = Environment.GetEnvironmentVariable("SQLCLIENT_XA_RESTART_CONTAINER")!;
        Assert.False(container.StartsWith('-'));
        var host = await Docker("inspect", "--type", "container", "--format", "{{.Config.Hostname}}", container);
        const string boot = "SELECT create_date FROM sys.databases WHERE name = 'tempdb'";
        using var observer = new SqlConnection(new SqlConnectionStringBuilder(cs) { InitialCatalog = "master" }.ConnectionString);
        Assert.Equal(host.Trim(), await observer.ExecuteScalarAsync<string>("SELECT CONVERT(nvarchar(128), SERVERPROPERTY('MachineName'))"), ignoreCase: true);
        var before = await observer.ExecuteScalarAsync<DateTime>(boot);
        var published = await PublishedLoopbackEndpoint(container);
        bool usedPublishedEndpoint = published is not null &&
            new SqlConnectionStringBuilder(cs).DataSource.Replace("tcp:", "", StringComparison.OrdinalIgnoreCase) == published;
        var id = Guid.NewGuid();
        var xid = XaXid.Create();
        using (var rm = XaResource.Open(cs))
        {
            rm.Start(xid).Execute("INSERT dbo.SqlClientXaProbe (Id) VALUES (@id)", new { id });
            Assert.Equal(XaVote.Ok, rm.End());
            Assert.Equal(XaVote.Ok, rm.Prepare(xid));
        }

        await Docker("restart", container);
        if (usedPublishedEndpoint)
        {
            var updated = await PublishedLoopbackEndpoint(container) ?? throw new InvalidOperationException("Lost published SQL endpoint.");
            cs = new SqlConnectionStringBuilder(cs) { DataSource = updated }.ConnectionString;
            observer.ConnectionString = new SqlConnectionStringBuilder(cs) { InitialCatalog = "master" }.ConnectionString;
        }
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        await WaitForLogin(observer, deadline.Token);
        // master can accept logins while tempdb still reports the previous boot's timestamp.
        while (await observer.ExecuteScalarAsync<DateTime>(new CommandDefinition(boot, cancellationToken: deadline.Token)) <= before)
            await Task.Delay(250, deadline.Token);
        using var recovery = XaResource.Open(cs);
        Assert.Contains(xid, recovery.Recover());
        recovery.Commit(xid);
        Assert.DoesNotContain(xid, recovery.Recover());
        using var data = new SqlConnection(cs);
        await WaitForLogin(data, deadline.Token);
        Assert.Equal(1, await data.ExecuteAsync("DELETE dbo.SqlClientXaProbe WHERE Id = @id", new { id }));
    }

    private static async Task WaitForLogin(SqlConnection connection, CancellationToken token)
    {
        while (true)
        {
            try { await connection.OpenAsync(token); return; }
            catch (SqlException) when (!token.IsCancellationRequested) { await Task.Delay(1000, token); }
        }
    }

    // Docker may allocate a new host port when a container with -p 127.0.0.1::1433 restarts.
    private static async Task<string?> PublishedLoopbackEndpoint(string container)
    {
        var binding = await Docker("inspect", "--format",
            "{{range (index .NetworkSettings.Ports \"1433/tcp\")}}{{println .HostIp .HostPort}}{{end}}", container);
        foreach (var line in binding.Split('\n'))
        {
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts is ["127.0.0.1", var port]) return $"127.0.0.1,{port}";
        }
        return null;
    }

    private static async Task<string> Docker(params string[] arguments)
    {
        var info = new ProcessStartInfo("docker") { UseShellExecute = false, RedirectStandardOutput = true };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        using var child = Process.Start(info) ?? throw new InvalidOperationException("Could not run Docker.");
        var result = await child.StandardOutput.ReadToEndAsync();
        await child.WaitForExitAsync();
        Assert.Equal(0, child.ExitCode);
        return result;
    }
}
