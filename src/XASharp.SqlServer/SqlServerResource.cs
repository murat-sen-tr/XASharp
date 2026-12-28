using System.Data.Common;
using Microsoft.Data.SqlClient;
using XASharp.SqlServer.Xa;

namespace XASharp.SqlServer;

public sealed class SqlServerResource(string key, string connectionString, XaOutcomeTables? tables) : IIsolatedTransactionResource, ILastResource, IForgettableResource
{
    public SqlServerResource(string key, string connectionString) : this(key, connectionString, null) { }

    public string Key { get; } = key;

    public string RecoveryIdentity { get; } = Identity(connectionString, tables);

    private static string Identity(string connectionString, XaOutcomeTables? tables)
    {
        var settings = new SqlConnectionStringBuilder(connectionString);
        ArgumentException.ThrowIfNullOrWhiteSpace(settings.InitialCatalog);
        return "sqlserver:" + new SqlConnectionStringBuilder { DataSource = settings.DataSource, InitialCatalog = settings.InitialCatalog }.ConnectionString
            // Recovery under other names would read empty tables and could take committed work for missing work.
            + (tables is null or { IsDefault: true } ? "" : $";outcome={tables.Registration},{tables.Commit}");
    }

    private static XaXid Xid(BranchId branch) => new(0x53515841, branch.GlobalId.ToByteArray(), branch.Qualifier.ToByteArray());

    public ITransactionBranch Start(BranchId id, TimeSpan remaining) => Start(id, remaining, System.Data.IsolationLevel.Unspecified);

    public ITransactionBranch Start(BranchId id, TimeSpan remaining, System.Data.IsolationLevel isolation)
    {
        if (remaining <= TimeSpan.Zero) throw new TimeoutException();
        var resource = XaResource.Open(connectionString, tables);
        var xid = Xid(id);
        try
        {
            var data = resource.StartTracked(xid, out _, checked((int)Math.Ceiling(remaining.TotalSeconds)), isolation);
            return new Branch(resource, xid, data);
        }
        catch { resource.Dispose(); throw; }
    }

    public void Resolve(BranchId id, Decision decision)
    {
        if (decision is not (Decision.Commit or Decision.Rollback)) throw new ArgumentOutOfRangeException(nameof(decision));
        var xid = Xid(id);
        using var rm = XaResource.Open(connectionString, tables);
        if (decision == Decision.Rollback)
        {
            rm.RollbackTracked(xid);
            return;
        }
        try
        {
            rm.Commit(xid);
        }
        catch (XaException ex) when (ex.Status == -4) // XAER_NOTA can also mean an earlier reply was lost.
        {
            var actual = XaBranchOutcomes.Read(connectionString, xid, tables);
            if (actual != XaBranchOutcome.Committed)
                throw new InvalidOperationException($"SQL Server branch {xid}: expected commit, observed {actual}.", ex);
        }
    }

    public void Attach(BranchId id, DbConnection connection, DbTransaction transaction)
    {
        string database = new SqlConnectionStringBuilder(connectionString).InitialCatalog;
        if (!string.Equals(connection.Database, database, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException($"The connection uses database '{connection.Database}' instead of '{database}'.", nameof(connection));
        XaBranchOutcomes.RegisterLocal((SqlConnection)connection, (SqlTransaction)transaction, connectionString, Xid(id), tables);
    }

    public void Commit(BranchId id, DbConnection connection, DbTransaction transaction)
    {
        XaBranchOutcomes.RequireLocalMarker((SqlConnection)connection, (SqlTransaction)transaction, Xid(id), tables);
        transaction.Commit();
    }

    public void Forget(BranchId id) => XaBranchOutcomes.Forget(connectionString, Xid(id), tables);

    public Decision Confirm(BranchId id) => XaBranchOutcomes.ConfirmRollback(connectionString, Xid(id), tables) switch
    {
        XaBranchOutcome.Committed => Decision.Commit,
        XaBranchOutcome.RolledBack => Decision.Rollback,
        _ => throw new InvalidOperationException($"SQL Server branch {Xid(id)} has no readable outcome yet.")
    };

    private sealed class Branch(XaResource rm, XaXid xid, SqlConnection connection) : ITransactionBranch
    {
        private bool ended;
        public DbConnection Connection { get; } = connection;

        public PrepareVote Prepare()
        {
            var end = rm.End();
            ended = true;
            return end == XaVote.ReadOnly || rm.Prepare(xid) == XaVote.ReadOnly ? PrepareVote.ReadOnly : PrepareVote.Prepared;
        }

        public void EndForRollback()
        {
            if (!ended) { rm.End(success: false); ended = true; }
        }

        public void Dispose() => rm.Dispose();
    }
}
