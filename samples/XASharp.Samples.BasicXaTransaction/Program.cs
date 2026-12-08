using XASharp.SqlServer.Xa;

var connectionString = Environment.GetEnvironmentVariable("SQLCLIENT_XA_TEST_CONNECTION")
    ?? throw new InvalidOperationException("Set SQLCLIENT_XA_TEST_CONNECTION for the dedicated test database.");
var builder = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(connectionString);
if (!string.Equals(builder.InitialCatalog, "SqlClientXaTest", StringComparison.OrdinalIgnoreCase))
    throw new InvalidOperationException("The sample requires the dedicated SqlClientXaTest database.");

string mode = args.Length > 0 ? args[0] : "basic";
if (args.Length != 0 && (args.Length != 2 || mode is not ("--hold-after-prepare" or "--prepare-only" or "--commit-recovered")))
    throw new ArgumentException("Expected no arguments or --hold-after-prepare|--prepare-only|--commit-recovered <unique marker GUID>.");
var marker = args.Length == 0 ? Guid.NewGuid() : Guid.Parse(args[1]);
var xid = args.Length == 0 ? XaXid.Create() : new XaXid(0x53515841, marker.ToByteArray(), [1]);
using var rm = XaResource.Open(connectionString);
if (mode == "--commit-recovered")
{
    if (!rm.Recover().Contains(xid)) throw new InvalidOperationException($"Missing prepared XID {xid}.");
    rm.Commit(xid);
    Console.WriteLine($"Committed recovered branch {xid}");
    return;
}
Console.WriteLine($"Starting {xid}");
var data = rm.Start(xid);
try
{
    using var command = data.CreateCommand();
    command.CommandText = "INSERT dbo.SqlClientXaProbe (Id) VALUES (@id)";
    command.Parameters.Add("@id", System.Data.SqlDbType.UniqueIdentifier).Value = marker;
    await command.ExecuteNonQueryAsync();
}
catch
{
    if (rm.End(success: false) != XaVote.ReadOnly) rm.Rollback(xid);
    throw;
}
if (rm.End() == XaVote.ReadOnly || rm.Prepare(xid) == XaVote.ReadOnly)
{
    Console.WriteLine($"Read-only vote for {xid}");
    return;
}
Console.WriteLine($"Prepared {xid}");
if (mode == "--prepare-only") return;
if (mode == "--hold-after-prepare")
{
    // The integration test terminates this process while the branch is prepared.
    await Console.Out.FlushAsync();
    await Task.Delay(Timeout.InfiniteTimeSpan);
}
if (!rm.Recover().Contains(xid)) throw new InvalidOperationException("Expected prepared XID in recovery.");
rm.Commit(xid);
Console.WriteLine($"Committed {xid}");
