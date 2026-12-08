using System.Data;
using System.Reflection;
using Microsoft.Data.SqlClient;

namespace XASharp.SqlServer.Xa;

internal sealed class CookiePropagation
{
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
    private readonly PropertyInfo innerConnection;
    private readonly MethodInfo propagate;

    internal CookiePropagation(Assembly assembly)
    {
        Type RequireType(string name) => assembly.GetType(name) ?? throw Incompatible(name);

        string? package = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0];
        if (package != "8.0.0") throw Incompatible("package version 8.0.0");

        Type connection = RequireType("Microsoft.Data.SqlClient.SqlConnection");
        Type inner = RequireType("Microsoft.Data.SqlClient.Connection.SqlConnectionInternal");
        Type innerBase = RequireType("Microsoft.Data.ProviderBase.DbConnectionInternal");
        innerConnection = connection.GetProperty("InnerConnection", Instance, null, innerBase, Type.EmptyTypes, null)
            ?? throw Incompatible("SqlConnection.InnerConnection");
        propagate = inner.GetMethod("PropagateTransactionCookie", Instance, [typeof(byte[])])
            ?? throw Incompatible("SqlConnectionInternal.PropagateTransactionCookie(byte[])");

        Type parser = RequireType("Microsoft.Data.SqlClient.Parser.TdsParser");
        Type state = RequireType("Microsoft.Data.SqlClient.Parser.TdsParserStateObject");
        var parserMethod = parser.GetMethod("PropagateDistributedTransaction", Instance, [typeof(byte[]), typeof(int), state]);
        if (propagate.ReturnType != typeof(void) || parserMethod?.ReturnType != typeof(void))
            throw Incompatible("TdsParser.PropagateDistributedTransaction(byte[], int, TdsParserStateObject)");

        NotSupportedException Incompatible(string member) =>
            new($"Incompatible SqlClient binary ({assembly.FullName}). Expected {member} from package 8.0.0.");
    }

    internal void Send(SqlConnection connection, byte[]? cookie)
    {
        var inner = innerConnection.GetValue(connection);
        if (connection.State != ConnectionState.Open || !propagate.DeclaringType!.IsInstanceOfType(inner))
            throw new InvalidOperationException("Cookie propagation requires an open physical SqlConnection.");

        propagate.Invoke(inner, BindingFlags.DoNotWrapExceptions, null, [cookie], null);
    }
}
