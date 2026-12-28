using System.Collections.Concurrent;
using System.Data;
using Microsoft.Data.SqlClient;

namespace XASharp.SqlServer.Xa;

/// <summary>Single-caller XA control session for a standalone SQL Server instance.</summary>
public sealed class XaResource : IDisposable
{
    private static readonly Lazy<CookiePropagation> Propagation = new(() => new(typeof(SqlConnection).Assembly));
    private readonly SqlConnection control;
    private readonly XaProcedures xp;
    private readonly string connectionString;
    private readonly XaOutcomeTables? tables;
    private SqlConnection? data;
    private XaXid? active;
    private Guid physicalId;
    private bool disposed;

    private XaResource(string connectionString, XaOutcomeTables? tables)
    {
        this.tables = tables;
        this.connectionString = connectionString;
        // DTC resolution must work even when recovery is blocking login to the application database.
        control = OpenShared(new SqlConnectionStringBuilder(connectionString) { InitialCatalog = "master" }.ConnectionString, "control");
        xp = new(control);
    }

    public static XaResource Open(string connectionString) => Open(connectionString, null);

    /// <summary>Opens a control session whose tracked branches use the given outcome tables.</summary>
    public static XaResource Open(string connectionString, XaOutcomeTables? tables)
    {
        _ = Propagation.Value;
        var resource = new XaResource(IsolatedConnectionString(connectionString), tables);
        try
        {
            resource.xp.Initialize();
            return resource;
        }
        catch
        {
            resource.Dispose();
            throw;
        }
    }

    internal static string IsolatedConnectionString(string connectionString) =>
        new SqlConnectionStringBuilder(connectionString)
        {
            Enlist = false, Pooling = false, MultipleActiveResultSets = false, ConnectRetryCount = 0
        }.ConnectionString;

    // SqlClient opens the sessions of one pool one after another, so a burst on an empty pool would queue for every
    // login ahead of it and run into the connect timeout. One caller at a time uses the pool, which takes microseconds
    // when a session is idle. A caller whose turn does not come soon logs in by itself, without the pool.
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> PoolTurns = new();
    private const int PoolTurnMilliseconds = 50;

    internal static SqlConnection OpenShared(string connectionString, string role)
    {
        string pooled = PooledConnectionString(connectionString, role);
        var turn = PoolTurns.GetOrAdd(pooled, _ => new(1));
        bool usePool = turn.Wait(PoolTurnMilliseconds);
        try
        {
            var session = new SqlConnection(usePool ? pooled : new SqlConnectionStringBuilder(pooled) { Pooling = false }.ConnectionString);
            try { session.Open(); return session; }
            catch { session.Dispose(); throw; }
        }
        finally { if (usePool) turn.Release(); }
    }

    // Control and observer sessions are reused from a SqlClient pool per role. The role suffix on the caller's
    // application name keeps these pools apart from each other and from the application's own pools.
    // Data sessions stay unpooled: a pooled one could hand an unfinished XA branch to the next borrower.
    internal static string PooledConnectionString(string connectionString, string role)
    {
        var settings = new SqlConnectionStringBuilder(IsolatedConnectionString(connectionString))
        {
            Pooling = true,
            ApplicationIntent = ApplicationIntent.ReadWrite,
            // Unpooled sessions tried the server on every call. Keep that during an outage instead of
            // replaying a cached login failure for up to a minute.
            PoolBlockingPeriod = PoolBlockingPeriod.NeverBlock
        };
        // The caller's sizes are for its own pool. A control session is held for a whole branch, and a transaction can
        // hold several while it opens the next, so the server's own connection limit is the only one that applies.
        settings.Remove("Min Pool Size");
        settings.MaxPoolSize = 32767;
        string suffix = $" [XASharp {role}]";
        string name = settings.ApplicationName;
        settings.ApplicationName = name[..Math.Min(name.Length, 128 - suffix.Length)] + suffix;
        return settings.ConnectionString;
    }

    /// <summary>Returns an already-open data connection owned by this association until End.</summary>
    public SqlConnection Start(XaXid xid, int timeoutSeconds = 60) =>
        StartCore(xid, timeoutSeconds, trackOutcome: false, out _);

    /// <summary>Starts a branch with a durable outcome registration in the application database.
    /// Returns the SQL Server transaction ID for diagnostics. Use the full XID to verify the result.</summary>
    public SqlConnection StartTracked(XaXid xid, out long sqlTransactionId, int timeoutSeconds = 60) =>
        StartCore(xid, timeoutSeconds, trackOutcome: true, out sqlTransactionId);

    public SqlConnection StartTracked(XaXid xid, out long sqlTransactionId, int timeoutSeconds, IsolationLevel isolation) =>
        StartCore(xid, timeoutSeconds, trackOutcome: true, out sqlTransactionId, isolation);

    private SqlConnection StartCore(XaXid xid, int timeoutSeconds, bool trackOutcome, out long sqlTransactionId,
        IsolationLevel isolation = IsolationLevel.Unspecified)
    {
        RequireDetached();
        ArgumentNullException.ThrowIfNull(xid);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(timeoutSeconds);
        var session = new SqlConnection(connectionString);
        bool started = false;
        try
        {
            session.Open();
            var cookie = xp.Start(xid, timeoutSeconds);
            started = true;
            if (cookie.Value is not byte[] { Length: > 0 and < 8000 } payload)
                throw new InvalidDataException("XA Start did not return a complete propagation cookie.");
            Propagation.Value.Send(session, payload);

            // A server acknowledgement and a live transaction are prerequisites for handing out the connection.
            using var probe = session.CreateCommand();
            probe.CommandText = isolation switch
            {
                IsolationLevel.Unspecified => "SELECT XACT_STATE()",
                IsolationLevel.ReadCommitted => "SET TRANSACTION ISOLATION LEVEL READ COMMITTED; SELECT XACT_STATE()",
                IsolationLevel.Serializable => "SET TRANSACTION ISOLATION LEVEL SERIALIZABLE; SELECT XACT_STATE()",
                _ => throw new NotSupportedException($"Unsupported XA session isolation: {isolation}.")
            };
            if (Convert.ToInt32(probe.ExecuteScalar()) != 1)
                throw new InvalidOperationException("The data session has no committable transaction after propagation.");

            sqlTransactionId = trackOutcome ? XaBranchOutcomes.Register(session, connectionString, xid, tables) : 0;
            active = xid;
            physicalId = session.ClientConnectionId;
            return data = session;
        }
        catch (Exception startError)
        {
            session.Dispose();
            if (started)
            {
                try
                {
                    // No application SQL could have run on this branch.
                    if (xp.End(xid, success: false) != XaVote.ReadOnly) xp.Complete("rollback", xid);
                }
                catch (Exception cleanupError)
                {
                    xp.Faulted = true;
                    throw new AggregateException($"XA association failed for {xid} and cleanup was not confirmed.", startError, cleanupError);
                }
            }
            throw;
        }
    }

    /// <summary>Ends work on the current branch, detaches the cookie, and releases the data connection.</summary>
    public XaVote End(bool success = true)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (active is null || data is null) throw new InvalidOperationException("No active association.");
        bool attached = data.State == ConnectionState.Open && data.ClientConnectionId == physicalId;
        if (success && !attached)
            throw new InvalidOperationException("The caller closed or replaced the enlisted physical connection. End with failure.");
        try
        {
            var vote = xp.End(active, success);
            if (attached) Propagation.Value.Send(data, null);
            return vote;
        }
        catch
        {
            xp.Faulted = true;
            throw;
        }
        finally
        {
            // An unacknowledged End is ambiguous. Retire the physical data session in all cases.
            CloseAssociation();
        }
    }

    public XaVote Prepare(XaXid xid) => Complete("prepare", xid);
    public void Commit(XaXid xid, bool onePhase = false) => Complete("commit", xid, onePhase);
    public void Rollback(XaXid xid) => Complete("rollback", xid);

    /// <summary>Deliver an owner's recorded rollback for its unique StartTracked XID in the
    /// original database with intact outcome history. Reserves a missing registration so a
    /// delayed StartTracked cannot hand out a connection. Use Read for observation.</summary>
    public void RollbackTracked(XaXid xid)
    {
        try { Rollback(xid); }
        catch (XaException ex) when (ex.Status == -4) { /* Reconcile XAER_NOTA from durable evidence below. */ }
        var outcome = XaBranchOutcomes.ConfirmRollback(connectionString, xid, tables);
        if (outcome != XaBranchOutcome.RolledBack)
            throw new InvalidOperationException($"SQL Server branch {xid}: expected rollback, observed {outcome}.");
    }

    /// <summary>Acknowledges a heuristic outcome. Call only after external reconciliation.</summary>
    public void Forget(XaXid xid) => Complete("forget", xid);

    public IReadOnlyList<XaXid> Recover()
    {
        RequireDetached();
        return xp.Recover();
    }

    private XaVote Complete(string operation, XaXid xid, bool onePhase = false)
    {
        RequireDetached();
        ArgumentNullException.ThrowIfNull(xid);
        return xp.Complete(operation, xid, onePhase);
    }

    private void RequireDetached()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (active is not null) throw new InvalidOperationException("End the active XA association first.");
    }

    private void CloseAssociation()
    {
        active = null;
        data?.Dispose();
        data = null;
    }

    /// <summary>Closes physical sessions. The caller owns the completion decision for every XID.</summary>
    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        // An unfinished branch or a failed call leaves the XA state of the control session unknown.
        // Clearing before Dispose makes the pool discard it on return instead of handing it out again.
        if (active is not null || xp.Faulted) SqlConnection.ClearPool(control);
        try { CloseAssociation(); }
        finally { control.Dispose(); }
    }
}
