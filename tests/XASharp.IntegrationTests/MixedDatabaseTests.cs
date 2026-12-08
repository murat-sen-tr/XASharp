using Dapper;
using Microsoft.Data.SqlClient;
using Npgsql;
using XASharp.SqlServer.Xa;
using Xunit;

namespace XASharp.IntegrationTests;

public sealed class MixedDatabaseFactAttribute : XaFactAttribute
{
    public MixedDatabaseFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("SQLCLIENT_XA_POSTGRES_TESTS") != "1")
            Skip = "Set SQLCLIENT_XA_POSTGRES_TESTS=1 to include the separate PostgreSQL test database.";
    }
}

public sealed class MixedDatabaseTests
{
    [MixedDatabaseFact]
    public Task BothPreparedParticipantsCommit() => Exercise(commit: true);

    [MixedDatabaseFact]
    public Task BothPreparedParticipantsRollBack() => Exercise(commit: false);

    private static async Task Exercise(bool commit)
    {
        var sqlString = BranchTests.ConnectionString;
        var pg = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SQLCLIENT_XA_POSTGRES_CONNECTION"))
        {
            Enlist = false, Pooling = false
        };
        if (pg.Database != "sqlclient_xa_test")
            throw new InvalidOperationException("Set SQLCLIENT_XA_POSTGRES_CONNECTION with Database=sqlclient_xa_test.");
        var marker = Guid.NewGuid();
        var sqlXid = new XaXid(0x53515841, marker.ToByteArray(), [1]);
        // PostgreSQL's PREPARE TRANSACTION grammar requires a string literal. Only a generated GUID enters it.
        var pgId = $"sqlclient_xa_{marker:N}";
        using (var sql = XaResource.Open(sqlString))
        {
            var data = sql.Start(sqlXid);
            await data.ExecuteAsync("INSERT dbo.SqlClientXaProbe (Id) VALUES (@marker)", new { marker });
            Assert.Equal(XaVote.Ok, sql.End());
            Assert.Equal(XaVote.Ok, sql.Prepare(sqlXid));
        }
        try
        {
            await using var writer = new NpgsqlConnection(pg.ConnectionString);
            await writer.OpenAsync();
            await writer.ExecuteAsync("START TRANSACTION", commandType: System.Data.CommandType.Text);
            await writer.ExecuteAsync("INSERT INTO public.sqlclient_xa_probe (id) VALUES (@marker)", new { marker });
            await writer.ExecuteAsync($"PREPARE TRANSACTION '{pgId}'");
        }
        catch
        {
            // SQL was prepared, and no commit decision has been made.
            using var sql = XaResource.Open(sqlString);
            sql.Rollback(sqlXid);
            throw;
        }

        using var recovery = XaResource.Open(sqlString);
        await using var pgRecovery = new NpgsqlConnection(pg.ConnectionString);
        await pgRecovery.OpenAsync();
        Assert.Contains(sqlXid, recovery.Recover());
        Assert.Equal(1, await pgRecovery.ExecuteScalarAsync<int>(
            "SELECT count(*) FROM pg_prepared_xacts WHERE gid = @pgId AND database = current_database()", new { pgId }));
        if (commit)
        {
            recovery.Commit(sqlXid);
            await pgRecovery.ExecuteAsync($"COMMIT PREPARED '{pgId}'");
        }
        else
        {
            recovery.Rollback(sqlXid);
            await pgRecovery.ExecuteAsync($"ROLLBACK PREPARED '{pgId}'");
        }

        using var observer = new SqlConnection(sqlString);
        Assert.Equal(commit ? 1 : 0, await observer.ExecuteAsync("DELETE dbo.SqlClientXaProbe WHERE Id = @marker", new { marker }));
        Assert.Equal(commit ? 1 : 0, await pgRecovery.ExecuteAsync("DELETE FROM public.sqlclient_xa_probe WHERE id = @marker", new { marker }));
    }
}
