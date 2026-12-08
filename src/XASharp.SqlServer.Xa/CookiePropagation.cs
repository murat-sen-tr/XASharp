using System.Data;
using System.Reflection;
using Microsoft.Data.SqlClient;

namespace XASharp.SqlServer.Xa;

internal sealed class CookiePropagation
{
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
    private sealed record Layout(string Inner, string Parser, string State);
    private static readonly Layout V6 = new("Microsoft.Data.SqlClient.SqlInternalConnectionTds",
        "Microsoft.Data.SqlClient.TdsParser", "Microsoft.Data.SqlClient.TdsParserStateObject");
    // Only binaries with live XA evidence (docs/feasibility-report.md). 8.0.0 moved the same members into sub-namespaces.
    private static readonly IReadOnlyDictionary<string, Layout> Verified = new Dictionary<string, Layout>
    {
        ["6.1.6"] = V6,
        ["6.1.7"] = V6,
        ["8.0.0"] = new("Microsoft.Data.SqlClient.Connection.SqlConnectionInternal",
            "Microsoft.Data.SqlClient.Parser.TdsParser", "Microsoft.Data.SqlClient.Parser.TdsParserStateObject"),
    };
    private readonly PropertyInfo innerConnection;
    private readonly MethodInfo propagate;

    internal CookiePropagation(Assembly assembly)
    {
        Type RequireType(string name) => assembly.GetType(name) ?? throw Incompatible(name);

        string? package = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0];
        if (package is null || !Verified.TryGetValue(package, out var layout)) throw Incompatible("a verified package version");

        Type connection = RequireType("Microsoft.Data.SqlClient.SqlConnection");
        Type inner = RequireType(layout.Inner);
        Type innerBase = RequireType("Microsoft.Data.ProviderBase.DbConnectionInternal");
        innerConnection = connection.GetProperty("InnerConnection", Instance, null, innerBase, Type.EmptyTypes, null)
            ?? throw Incompatible("SqlConnection.InnerConnection");
        propagate = inner.GetMethod("PropagateTransactionCookie", Instance, [typeof(byte[])])
            ?? throw Incompatible($"{layout.Inner}.PropagateTransactionCookie(byte[])");

        Type parser = RequireType(layout.Parser);
        Type state = RequireType(layout.State);
        var parserMethod = parser.GetMethod("PropagateDistributedTransaction", Instance, [typeof(byte[]), typeof(int), state]);
        if (propagate.ReturnType != typeof(void) || parserMethod?.ReturnType != typeof(void))
            throw Incompatible($"{layout.Parser}.PropagateDistributedTransaction(byte[], int, TdsParserStateObject)");

        NotSupportedException Incompatible(string member) =>
            new($"Incompatible SqlClient binary ({assembly.FullName}). Expected {member} from package {string.Join(", ", Verified.Keys)}.");
    }

    internal void Send(SqlConnection connection, byte[]? cookie)
    {
        var inner = innerConnection.GetValue(connection);
        if (connection.State != ConnectionState.Open || !propagate.DeclaringType!.IsInstanceOfType(inner))
            throw new InvalidOperationException("Cookie propagation requires an open physical SqlConnection.");

        propagate.Invoke(inner, BindingFlags.DoNotWrapExceptions, null, [cookie], null);
    }
}
