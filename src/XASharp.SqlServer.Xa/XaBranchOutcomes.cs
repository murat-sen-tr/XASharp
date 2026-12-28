using System.Data;
using Microsoft.Data.SqlClient;

namespace XASharp.SqlServer.Xa;

public enum XaBranchOutcome { Unknown, Committed, RolledBack }

/// <summary>Durable local evidence for branches opened with XaResource.StartTracked.</summary>
public static class XaBranchOutcomes
{
    // Same evidence for a caller's local transaction. A separate session still publishes the registration.
    internal static void RegisterLocal(SqlConnection data, SqlTransaction transaction, string connectionString, XaXid xid, XaOutcomeTables? tables)
    {
        using var check = data.CreateCommand();
        check.Transaction = transaction;
        // The provider's commit ends only one level. A deeper one would keep the marker uncommitted.
        check.CommandText = """
            SELECT CASE WHEN @@TRANCOUNT <> 1 OR XACT_STATE() <> 1 THEN -1 ELSE delayed_durability END
                FROM sys.databases WHERE database_id = DB_ID()
            """;
        switch (Convert.ToInt32(check.ExecuteScalar()))
        {
            case -1: throw new InvalidOperationException("The last resource needs exactly one open, committable local transaction.");
            case 2: throw new NotSupportedException("DELAYED_DURABILITY = FORCED can lose an acknowledged commit after other participants commit.");
        }
        Register(data, XaResource.IsolatedConnectionString(connectionString), xid, tables, transaction);
    }

    // The marker must belong to the transaction that is about to commit, and its registration must be the published one.
    internal static void RequireLocalMarker(SqlConnection data, SqlTransaction transaction, XaXid xid, XaOutcomeTables? tables)
    {
        tables ??= XaOutcomeTables.Default;
        using var check = data.CreateCommand();
        check.Transaction = transaction;
        check.CommandText = $"""
            SELECT COUNT(*) FROM {tables.QuotedCommit} AS c JOIN {tables.QuotedRegistration} AS r
                ON r.Xid = c.Xid AND r.SqlTransactionId = c.SqlTransactionId
                WHERE c.Xid = @xid AND c.SqlTransactionId = CURRENT_TRANSACTION_ID() AND @@TRANCOUNT = 1 AND XACT_STATE() = 1;
            """;
        check.Parameters.Add(XidParameter(xid));
        if ((int)check.ExecuteScalar()! != 1)
            throw new InvalidOperationException($"The open local transaction cannot commit the marker for SQL Server branch {xid}. It was replaced, nested or doomed.");
    }

    internal static long Register(SqlConnection data, string connectionString, XaXid xid, XaOutcomeTables? tables, SqlTransaction? transaction = null)
    {
        tables ??= XaOutcomeTables.Default;
        using var mark = data.CreateCommand();
        mark.Transaction = transaction;
        mark.CommandText = $"""
            INSERT {tables.QuotedCommit} (Xid, SqlTransactionId)
            OUTPUT inserted.SqlTransactionId
            VALUES (@xid, CURRENT_TRANSACTION_ID());
            """;
        mark.Parameters.Add(XidParameter(xid));
        long transactionId = (long)mark.ExecuteScalar()!;

        // Publish registration only after the server acknowledges the marker in the XA branch.
        // A separate table lets this autocommit insert finish while the XA row is locked.
        using var observer = OpenObserver(connectionString);
        using var register = observer.CreateCommand();
        register.CommandText = $"INSERT {tables.QuotedRegistration} (Xid, SqlTransactionId) VALUES (@xid, @id)";
        register.Parameters.Add(XidParameter(xid));
        register.Parameters.Add("@id", SqlDbType.BigInt).Value = transactionId;
        try { register.ExecuteNonQuery(); }
        catch { SqlConnection.ClearPool(observer); throw; }
        return transactionId;
    }

    /// <summary>Query the original writable database. A missing registration or live lock yields Unknown.
    /// Connection and configuration failures propagate to the caller and leave the outcome unresolved.</summary>
    public static XaBranchOutcome Read(string connectionString, XaXid xid) => Read(connectionString, xid, null);

    /// <inheritdoc cref="Read(string, XaXid)"/>
    public static XaBranchOutcome Read(string connectionString, XaXid xid, XaOutcomeTables? tables)
    {
        ArgumentNullException.ThrowIfNull(xid);
        return Read(connectionString, "r.Xid = @xid", XidParameter(xid), tables);
    }

    /// <summary>Look up the ID returned by StartTracked in the same database and retained history.
    /// An absent or ambiguous ID yields Unknown. Use the full XID across database lifetimes.</summary>
    public static XaBranchOutcome Read(string connectionString, long sqlTransactionId) => Read(connectionString, sqlTransactionId, null);

    /// <inheritdoc cref="Read(string, long)"/>
    public static XaBranchOutcome Read(string connectionString, long sqlTransactionId, XaOutcomeTables? tables) =>
        Read(connectionString, "r.SqlTransactionId = @id", new SqlParameter("@id", SqlDbType.BigInt) { Value = sqlTransactionId }, tables);

    internal static XaBranchOutcome ConfirmRollback(string connectionString, XaXid xid, XaOutcomeTables? tables = null) =>
        Read(connectionString, "r.Xid = @xid", XidParameter(xid), tables, reserveRollback: true);

    private static XaBranchOutcome Read(string connectionString, string predicate, SqlParameter key, XaOutcomeTables? tables, bool reserveRollback = false)
    {
        tables ??= XaOutcomeTables.Default;
        using var observer = OpenObserver(connectionString);
        using var read = observer.CreateCommand();
        // The registration PK is shared by StartTracked and this reservation. A late registration
        // cannot return a usable session once recovery has claimed its XID. Leave conflicting
        // evidence untouched, including a marker whose registration is missing.
        string reserve = $"""
            INSERT {tables.QuotedRegistration} (Xid, SqlTransactionId)
                SELECT @xid, NULL
                WHERE NOT EXISTS (SELECT 1 FROM {tables.QuotedRegistration} WITH (UPDLOCK, HOLDLOCK) WHERE Xid = @xid)
                  AND NOT EXISTS (SELECT 1 FROM {tables.QuotedCommit} WITH (UPDLOCK, HOLDLOCK) WHERE Xid = @xid);
            """;
        read.CommandText = $"""
            SET LOCK_TIMEOUT 0;
            IF ISNULL(CONVERT(nvarchar(20), DATABASEPROPERTYEX(DB_NAME(), 'Updateability')), '') <> 'READ_WRITE'
                THROW 51003, 'XA outcome verification requires the original writable database.', 1;

            {(reserveRollback ? reserve : "")}
            -- Read both keys in a single locking statement, including a missing marker's key range.
            -- A snapshot could hide an uncommitted insert. A lock conflict must remain unresolved.
            SELECT CASE WHEN COUNT_BIG(*) = 1 THEN
                    MAX(CASE WHEN c.SqlTransactionId = r.SqlTransactionId THEN 1
                            WHEN c.Xid IS NULL THEN 2 ELSE 0 END) ELSE 0 END
                FROM {tables.QuotedRegistration} AS r WITH (HOLDLOCK)
                LEFT JOIN {tables.QuotedCommit} AS c WITH (UPDLOCK, HOLDLOCK) ON c.Xid = r.Xid
                WHERE {predicate};
            """;
        read.Parameters.Add(key);
        try { return (XaBranchOutcome)(int)read.ExecuteScalar()!; }
        // A lock timeout ends one statement. No transaction stays open, so the session remains reusable.
        catch (SqlException e) when (e.Number == 1222) { return XaBranchOutcome.Unknown; }
        catch { SqlConnection.ClearPool(observer); throw; }
    }

    // Both rows go together: a registration left without its marker would read as a rollback.
    internal static void Forget(string connectionString, XaXid xid, XaOutcomeTables? tables)
    {
        tables ??= XaOutcomeTables.Default;
        using var observer = OpenObserver(connectionString);
        using var forget = observer.CreateCommand();
        forget.CommandText = $"""
            SET LOCK_TIMEOUT 2000;
            SET XACT_ABORT ON;
            BEGIN TRANSACTION;
            DELETE {tables.QuotedCommit} WHERE Xid = @xid;
            DELETE {tables.QuotedRegistration} WHERE Xid = @xid;
            COMMIT;
            """;
        forget.Parameters.Add(XidParameter(xid));
        try { forget.ExecuteNonQuery(); }
        catch { SqlConnection.ClearPool(observer); throw; }
    }

    // Observer sessions come from their own pool. The pool resets a session only when it hands it out again,
    // so a failed batch could keep a transaction and its locks until then. Retire the pool instead.
    private static SqlConnection OpenObserver(string connectionString)
    {
        var observer = new SqlConnection(XaResource.PooledConnectionString(connectionString, "observer"));
        try { observer.Open(); }
        catch { observer.Dispose(); throw; }
        return observer;
    }

    private static SqlParameter XidParameter(XaXid xid) =>
        new("@xid", SqlDbType.VarChar, 266) { Value = xid.ToString() };
}
