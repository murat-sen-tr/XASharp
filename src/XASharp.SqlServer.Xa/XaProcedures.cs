using System.Data;
using System.Text;
using Microsoft.Data.SqlClient;

namespace XASharp.SqlServer.Xa;

public enum XaVote { Ok = 0, ReadOnly = 3 }

public sealed class XaException(string operation, int status, string message)
    : Exception($"XA {operation} returned {status}. {message}")
{
    public string Operation { get; } = operation;
    public int Status { get; } = status;
}

// The XPs take positional arguments. Parameter names here belong to the enclosing T-SQL batch.
internal sealed class XaProcedures(SqlConnection control)
{
    private const int OutputSize = 8000;
    private sealed record ServerInfo(int Major, string Instance, int EngineBits, int OsBits);
    private ServerInfo? server;

    /// <summary>Set when a call failed without an XA status, or with one other than XAER_NOTA.
    /// The session may then hold an association or an unread reply and must not be reused.</summary>
    internal bool Faulted { get; set; }

    private static SqlParameter Int(string name, int value) => new(name, SqlDbType.Int) { Value = value };
    private static SqlParameter Bytes(string name, ReadOnlySpan<byte> bytes) =>
        new(name, SqlDbType.VarBinary, Math.Max(1, bytes.Length)) { Value = bytes.ToArray() };
    private static SqlParameter Output(string name, SqlDbType type) =>
        new(name, type, type switch { SqlDbType.Int => 0, SqlDbType.NVarChar => 4000, _ => OutputSize }) { Direction = ParameterDirection.Output };

    private XaVote Execute(string operation, params SqlParameter[] arguments)
    {
        var status = Output("@status", SqlDbType.Int);
        var error = Output("@error", SqlDbType.NVarChar);
        using var cmd = control.CreateCommand();
        cmd.Parameters.Add(status);
        cmd.Parameters.Add(error);
        cmd.Parameters.AddRange(arguments);
        var positions = cmd.Parameters.Cast<SqlParameter>().Select(p =>
            p.Direction == ParameterDirection.Output ? p.ParameterName + " OUTPUT" : p.ParameterName);
        cmd.CommandText = $"EXEC master..xp_sqljdbc_xa_{operation} {string.Join(", ", positions)}";
        bool faulted = Faulted;
        Faulted = true;
        cmd.ExecuteNonQuery();
        // The SQL Server XA DLL returns SQL NULL in the status slot on some successful calls.
        // JDBC getInt reads SQL NULL as zero. Keep an accompanying diagnostic visible as a failure.
        int code;
        if (status.Value is int value) code = value;
        else if (status.Value == DBNull.Value && string.IsNullOrWhiteSpace(error.Value?.ToString())) code = 0;
        else
            throw new InvalidDataException($"XA {operation} did not return a status.");
        // XAER_NOTA only says the XID is unknown. The batch completed and the session holds no association.
        Faulted = faulted || code is not (0 or 3 or -4);
        if (code == 0 || (code == 3 && operation is "prepare" or "end"))
            return (XaVote)code;
        throw new XaException(operation, code, error.Value?.ToString()?.Trim() ?? "");
    }

    internal void Initialize() => Execute("init_ex", Output("@version", SqlDbType.NVarChar));

    private ServerInfo ReadServerInfo()
    {
        bool faulted = Faulted;
        Faulted = true;
        using var cmd = control.CreateCommand();
        cmd.CommandText = """
            SELECT CONVERT(int, SERVERPROPERTY('ProductMajorVersion')),
                   COALESCE(CONVERT(nvarchar(128), SERVERPROPERTY('InstanceName')), N'MSSQLSERVER'),
                   CONVERT(nvarchar(128), SERVERPROPERTY('Edition')), @@VERSION
            """;
        using var r = cmd.ExecuteReader();
        if (!r.Read()) throw new InvalidDataException("SQL Server did not return its instance information.");
        var build = r.GetString(3);
        int osBits = build.Contains("Linux") || build.Contains("Azure") || build.Contains("<X64>", StringComparison.OrdinalIgnoreCase)
            ? 64 : build.Contains("<X86>", StringComparison.OrdinalIgnoreCase) ? 32
            : throw new NotSupportedException("Could not determine the server OS architecture.");
        var info = new ServerInfo(r.GetInt32(0), r.GetString(1), r.GetString(2).Contains("(64-bit)") ? 64 : 32, osBits);
        Faulted = faulted;
        return info;
    }

    internal SqlParameter Start(XaXid xid, int timeoutSeconds)
    {
        server ??= ReadServerInfo();
        var cookie = Output("@cookie", SqlDbType.VarBinary);
        Execute("start", Bytes("@gid", xid.GlobalId), Bytes("@bid", xid.BranchId), Int("@flags", 0), cookie,
            Int("@timeout", timeoutSeconds), Int("@format", xid.FormatId), Output("@version", SqlDbType.NVarChar),
            Int("@major", server.Major), Int("@nameLength", server.Instance.Length), Bytes("@instance", Encoding.UTF8.GetBytes(server.Instance)),
            Int("@engineBits", server.EngineBits), Int("@osBits", server.OsBits), Int("@timeoutSet", 1), Output("@uow", SqlDbType.VarBinary));
        return cookie;
    }

    internal XaVote End(XaXid xid, bool success) => Execute("end", Bytes("@gid", xid.GlobalId), Bytes("@bid", xid.BranchId),
        Int("@flags", success ? 0x04000000 : 0x20000000), Int("@format", xid.FormatId), Output("@uow", SqlDbType.VarBinary));

    internal XaVote Complete(string operation, XaXid xid, bool onePhase = false)
    {
        var args = new List<SqlParameter> { Bytes("@gid", xid.GlobalId), Bytes("@bid", xid.BranchId) };
        if (operation == "commit") args.Add(Int("@flags", onePhase ? 0x40000000 : 0));
        args.Add(Int("@format", xid.FormatId));
        return Execute(operation, args.ToArray());
    }

    internal IReadOnlyList<XaXid> Recover()
    {
        var result = Output("@xids", SqlDbType.VarBinary);
        Execute("recover", Int("@flags", 0x01000000 | 0x00800000), result);
        if (result.Value is DBNull or null) return [];
        var bytes = (byte[])result.Value;
        if (bytes.Length == OutputSize)
            throw new InvalidDataException("XA recovery filled the output buffer. The scan may be incomplete.");
        return XaXid.DecodeRecovery(bytes);
    }
}
