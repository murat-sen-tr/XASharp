using System.Reflection;
using Microsoft.Data.SqlClient;
using Xunit;

namespace XASharp.SqlServer.Xa.Tests;

public sealed class ProtocolTests
{
    [Fact]
    public void LoadedProviderHasExpectedCookieMethods()
    {
        var provider = typeof(SqlConnection).Assembly;
        var version = provider.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;
        // Proves the run loaded the SqlClient build it was compiled for, not a silently substituted one.
        var requested = typeof(ProtocolTests).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .Single(a => a.Key == "XaSqlClientVersion").Value!.Trim('[', ']');
        Assert.StartsWith(requested + "+", version);
        _ = new CookiePropagation(provider);
    }

    [Fact]
    public void RejectsUnrecognizedAssemblyBeforeOpeningAnyConnection() =>
        Assert.Throws<NotSupportedException>(() => new CookiePropagation(typeof(ProtocolTests).Assembly));

    [Fact]
    public void RejectsPropagationOnClosedConnection()
    {
        using var connection = new SqlConnection();
        var propagation = new CookiePropagation(typeof(SqlConnection).Assembly);
        Assert.Throws<InvalidOperationException>(() => propagation.Send(connection, [1]));
    }

    [Fact]
    public void ConnectionsExcludePoolEnlistmentMarsAndIdleReconnect()
    {
        var value = XaResource.IsolatedConnectionString("Server=test;Database=testdb;Pooling=true;Enlist=true;MultipleActiveResultSets=true;ConnectRetryCount=4");
        var settings = new SqlConnectionStringBuilder(value);
        Assert.False(settings.Pooling);
        Assert.False(settings.Enlist);
        Assert.False(settings.MultipleActiveResultSets);
        Assert.Equal(0, settings.ConnectRetryCount);
        Assert.Equal("testdb", settings.InitialCatalog);
    }

    [Fact]
    public void ControlAndObserverPoolsKeepIsolationAndTagTheCallersApplicationName()
    {
        const string caller = "Server=test;Database=testdb;Application Name=orders;Pooling=false;Enlist=true;MultipleActiveResultSets=true;"
            + "ConnectRetryCount=4;Min Pool Size=2;Max Pool Size=5;Application Intent=ReadOnly";
        var control = new SqlConnectionStringBuilder(XaResource.PooledConnectionString(caller, "control"));
        var observer = new SqlConnectionStringBuilder(XaResource.PooledConnectionString(caller, "observer"));
        foreach (var settings in new[] { control, observer })
        {
            Assert.True(settings.Pooling);
            Assert.False(settings.Enlist);
            Assert.False(settings.MultipleActiveResultSets);
            Assert.Equal(0, settings.ConnectRetryCount);
            Assert.Equal(PoolBlockingPeriod.NeverBlock, settings.PoolBlockingPeriod);
            Assert.Equal(ApplicationIntent.ReadWrite, settings.ApplicationIntent);
            Assert.Equal(new SqlConnectionStringBuilder().MinPoolSize, settings.MinPoolSize);
            Assert.Equal(new SqlConnectionStringBuilder().MaxPoolSize, settings.MaxPoolSize);
            Assert.Equal("testdb", settings.InitialCatalog);
        }
        Assert.Equal("orders [XASharp control]", control.ApplicationName);
        Assert.Equal("orders [XASharp observer]", observer.ApplicationName);
        Assert.StartsWith("Core Microsoft SqlClient", new SqlConnectionStringBuilder(XaResource.PooledConnectionString("Server=test", "control")).ApplicationName);

        var longName = new SqlConnectionStringBuilder(XaResource.PooledConnectionString($"Server=test;Application Name={new string('a', 128)}", "observer")).ApplicationName;
        Assert.Equal(128, longName.Length);
        Assert.EndsWith("a [XASharp observer]", longName);
    }

    [Fact]
    public void RecoveryDecodesAdjacentLittleEndianRecords()
    {
        var result = XaXid.DecodeRecovery(Convert.FromHexString("785634120201CAFE42FEFFFFFF010011"));
        Assert.Equal([new XaXid(0x12345678, [0xca, 0xfe], [0x42]), new XaXid(-2, [0x11], [])], result);
        Assert.Empty(XaXid.DecodeRecovery([]));
    }

    [Theory]
    [InlineData("0100")]
    [InlineData("FFFFFFFF010001")]
    [InlineData("000000000000")]
    [InlineData("00000000010201")]
    [InlineData("000000004100")]
    [InlineData("000000000141")]
    [InlineData("785634120101ABCD00")]
    public void InvalidRecoveryFailsTheWholeScan(string hex) =>
        Assert.Throws<InvalidDataException>(() => XaXid.DecodeRecovery(Convert.FromHexString(hex)));

    [Fact]
    public void XidCopiesInputsAndSupportsTheXaBounds()
    {
        byte[] part = new byte[64];
        var xid = new XaXid(1, part, part);
        part[0] = 1;
        Assert.Equal(new XaXid(1, new byte[64], new byte[64]), xid);
        Assert.Equal(new XaXid(1, new byte[64], new byte[64]).GetHashCode(), xid.GetHashCode());
        Assert.Throws<ArgumentOutOfRangeException>(() => new XaXid(1, [], []));
        Assert.Throws<ArgumentOutOfRangeException>(() => new XaXid(1, new byte[65], []));
        Assert.Throws<ArgumentOutOfRangeException>(() => new XaXid(1, [1], new byte[65]));
        Assert.Throws<ArgumentOutOfRangeException>(() => new XaXid(-1, [1], []));
    }
}
