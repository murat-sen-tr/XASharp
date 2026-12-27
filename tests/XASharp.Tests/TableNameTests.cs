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
