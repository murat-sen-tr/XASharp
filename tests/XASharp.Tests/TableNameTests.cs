using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Logging;
using XASharp.Http;
using XASharp.PostgreSql;
using XASharp.SqlServer;
using XASharp.SqlServer.Xa;
using Xunit;

namespace XASharp.Tests;

public sealed class TableNameTests
{
    private const string Sql = "Server=db;Database=orders", Pg = "Host=db;Database=ledger";

    // Journals written before the names were configurable must keep matching.
    [Fact]
    public void DefaultNamesKeepTheRecoveryIdentity()
    {
        Assert.Equal("sqlserver:Data Source=db;Initial Catalog=orders", new SqlServerResource("sql", Sql).RecoveryIdentity);
        Assert.Equal("postgres:Host=db;Port=5432;Database=ledger", new PostgresResource("pg", Pg).RecoveryIdentity);
        Assert.Equal(new SqlServerResource("sql", Sql).RecoveryIdentity,
            new SqlServerResource("sql", Sql, new XaOutcomeTables("dbo.XaBranchRegistration", "dbo.XaBranchCommit")).RecoveryIdentity);
        Assert.Equal(new PostgresResource("pg", Pg).RecoveryIdentity, new PostgresResource("pg", Pg, "public.xa_branch_outcome").RecoveryIdentity);
    }

    [Fact]
    public void EveryCustomNameEntersTheRecoveryIdentity()
    {
        string[] identities =
        [
            new SqlServerResource("sql", Sql).RecoveryIdentity,
            new SqlServerResource("sql", Sql, new XaOutcomeTables("ops.Registration", "ops.Marker")).RecoveryIdentity,
            new SqlServerResource("sql", Sql, new XaOutcomeTables("ops.Registration")).RecoveryIdentity,
            new SqlServerResource("sql", Sql, new XaOutcomeTables(commit: "ops.Marker")).RecoveryIdentity,
            new PostgresResource("pg", Pg).RecoveryIdentity,
            new PostgresResource("pg", Pg, "ops.outcome").RecoveryIdentity
        ];
        Assert.Equal(identities.Length, identities.Distinct().Count());
    }

    // Optional parameters replace a signature instead of adding one. Applications compiled earlier look up the exact one.
    [Fact]
    public void SignaturesCompiledAgainstPreview3StillExist()
    {
        Type text = typeof(string);
        Assert.NotNull(typeof(SqlServerResource).GetConstructor([text, text]));
        Assert.NotNull(typeof(PostgresResource).GetConstructor([text, text]));
        Assert.NotNull(typeof(PostgresHttpParticipant).GetConstructor([text, text, text]));
        Assert.NotNull(typeof(XaResource).GetMethod(nameof(XaResource.Open), [text]));
        Assert.NotNull(typeof(XaBranchOutcomes).GetMethod(nameof(XaBranchOutcomes.Read), [text, typeof(XaXid)]));
        Assert.NotNull(typeof(XaBranchOutcomes).GetMethod(nameof(XaBranchOutcomes.Read), [text, typeof(long)]));
        Assert.Single(Mappings(), m => m.GetParameters().Length == 6);
    }

    [Fact]
    public void MappedParticipantAcceptsCustomTables() =>
        Assert.Single(Mappings(), m => m.GetParameters().Any(p => p.ParameterType == typeof(PostgresHttpTables)));

    // A participant restarted under other names would see no trace of earlier branches and could repeat their work.
    [Theory]
    [InlineData(false, "ledger", false)]
    [InlineData(true, "ledger", true)]
    [InlineData(true, "ledger;ops.outcome,ops.request,ops.reply", false)]
    public async Task ParticipantRefusesCallersThatExpectOtherTables(bool custom, string expected, bool refused)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        await using var app = builder.Build();
        app.Urls.Add("http://127.0.0.1:0");
        var tables = custom ? new PostgresHttpTables("ops.outcome", "ops.request", "ops.reply") : null;
        app.MapParticipantDecisions("/xa", new PostgresHttpParticipant("ledger", "Host=127.0.0.1;Port=1;Database=ledger;Timeout=2", "token", tables));
        await app.StartAsync();
        using var http = new HttpClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{app.Urls.Single()}/xa/{Guid.NewGuid():N}/{Guid.NewGuid():N}/rollback");
        request.Headers.Authorization = new("Bearer", "token");
        request.Headers.Add("X-XA-Participant", expected);
        using var response = await http.SendAsync(request);
        // The unreachable database answers 500 once the caller has been accepted.
        Assert.Equal(refused ? HttpStatusCode.Conflict : HttpStatusCode.InternalServerError, response.StatusCode);
    }

    // Otherwise a base name copied from a caller's configuration would look the same as the original tables.
    [Fact]
    public void AnAlreadyExpandedIdentityIsNotAParticipantName()
    {
        var tables = new PostgresHttpTables("ops.outcome", "ops.request", "ops.reply");
        foreach (var name in new[] { "ledger;v1", "ledger;1.0,2.0,3.0" })
            Assert.Equal(name, new PostgresHttpTables().Identify(name));
        Assert.Throws<ArgumentException>(() => tables.Identify(tables.Identify("ledger")));
        Assert.Throws<ArgumentException>(() => new PostgresHttpParticipant(tables.Identify("ledger"), Pg, "token"));
    }

    private static IEnumerable<System.Reflection.MethodInfo> Mappings() =>
        typeof(PostgresParticipantEndpoints).GetMethods().Where(m => m.Name == nameof(PostgresParticipantEndpoints.MapPostgresParticipant));

    [Theory]
    [InlineData("")]
    [InlineData("outcome")]
    [InlineData("db.ops.outcome")]
    [InlineData("ops.")]
    [InlineData(".outcome")]
    [InlineData("ops.out come")]
    [InlineData("ops.1outcome")]
    [InlineData("ops.outcome\n")]
    [InlineData("ops.outcome;drop table x")]
    [InlineData("[ops].[outcome]")]
    [InlineData("\"ops\".\"outcome\"")]
    [InlineData("ops.işaret")]
    [InlineData("ops.a234567890123456789012345678901234567890123456789012345678901234")] // PostgreSQL would silently truncate 64 bytes.
    public void NamesThatAreNotPlainSchemaAndTableAreRejected(string name)
    {
        Assert.Throws<ArgumentException>(() => new XaOutcomeTables(name));
        Assert.Throws<ArgumentException>(() => new XaOutcomeTables(commit: name));
        Assert.Throws<ArgumentException>(() => new PostgresResource("pg", Pg, name));
        Assert.Throws<ArgumentException>(() => new PostgresHttpTables(outcome: name));
        Assert.Throws<ArgumentException>(() => new PostgresHttpTables(request: name));
        Assert.Throws<ArgumentException>(() => new PostgresHttpTables(reply: name));
    }

    [Fact]
    public void OneTableCannotPlayTwoRoles()
    {
        Assert.Throws<ArgumentException>(() => new XaOutcomeTables("ops.marker", "OPS.Marker"));
        Assert.Throws<ArgumentException>(() => new PostgresHttpTables("ops.a", "ops.a", "ops.b"));
        Assert.Throws<ArgumentException>(() => new PostgresHttpTables("ops.a", "ops.b", "ops.b"));
    }
}
