using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Transactions;

namespace XASharp.SystemTransactions;

/// <summary>A logical connection that opens on the local TransactionScope or the branch imported for this request.</summary>
public sealed class ScopeConnection : DbConnection
{
    internal sealed record Binding(ConnectionLease Lease, Func<bool> IsCurrent, Action<string> Veto, string? AmbientId = null);
    private readonly Func<Binding> bind;
    private readonly object lifecycle = new();
    private readonly HashSet<ScopeCommand> commands = [];
    private Binding? active;
    private bool disposed;

    public ScopeConnection(TransactionScopeAdapter adapter, string resource)
    {
        ArgumentNullException.ThrowIfNull(adapter);
        ArgumentException.ThrowIfNullOrWhiteSpace(resource);
        bind = () =>
        {
            var (id, owner) = adapter.JoinCurrent();
            return new Binding(owner.Rent(resource), () =>
            {
                var info = Transaction.Current?.TransactionInformation;
                return info?.LocalIdentifier == id && info.Status == System.Transactions.TransactionStatus.Active;
            }, owner.SetRollbackOnly, id);
        };
    }

    internal ScopeConnection(Func<Binding> bind) => this.bind = bind;

    internal DbConnection Session
    {
        get
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var current = active ?? throw new InvalidOperationException("Open the scoped connection first.");
            if (!current.IsCurrent())
                throw new InvalidOperationException("The connection belongs to another or completed scope.");
            return current.Lease.Connection;
        }
    }

    public override ConnectionState State => active?.Lease.Connection.State ?? ConnectionState.Closed;
    [AllowNull] public override string ConnectionString { get => ""; set => throw new NotSupportedException(); }
    public override string Database => active is null ? string.Empty : Session.Database;
    public override string DataSource => active is null ? string.Empty : Session.DataSource;
    public override string ServerVersion => Session.ServerVersion;
    // DbConnection.OpenAsync checks cancellation then calls Open. Native XA branch start is synchronous.
    public override void Open()
    {
        lock (lifecycle)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (active is not null) throw new InvalidOperationException("The scoped connection is already open.");
            active = bind();
            OnStateChange(new StateChangeEventArgs(ConnectionState.Closed, ConnectionState.Open));
        }
    }
    public override void ChangeDatabase(string databaseName) => throw new NotSupportedException();
    public override void EnlistTransaction(Transaction? transaction)
    {
        if (transaction is null || transaction.TransactionInformation.LocalIdentifier != active?.AmbientId)
            throw new NotSupportedException("The connection is bound to its original ambient transaction.");
        _ = Session;
    }
    protected override DbTransaction BeginDbTransaction(System.Data.IsolationLevel isolationLevel) =>
        throw new NotSupportedException("Use TransactionScope to control the transaction on this connection.");

    protected override DbCommand CreateDbCommand()
    {
        lock (lifecycle)
        {
            var command = new ScopeCommand(this, Session.CreateCommand());
            commands.Add(command);
            return command;
        }
    }
    internal void Forget(ScopeCommand command) { lock (lifecycle) commands.Remove(command); }

    public override void Close()
    {
        lock (lifecycle) CloseBinding();
    }

    private void CloseBinding()
    {
        var held = active;
        if (held is null) return;
        active = null;
        try
        {
            List<Exception>? failures = null;
            foreach (var command in commands.ToArray())
            {
                try { command.Dispose(); }
                catch (Exception ex) { (failures ??= []).Add(ex); }
            }
            if (failures is not null)
            {
                held.Veto("A scoped command failed to close.");
                throw new AggregateException(failures);
            }
        }
        finally
        {
            held.Lease.Dispose();
            OnStateChange(new StateChangeEventArgs(ConnectionState.Open, ConnectionState.Closed));
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            lock (lifecycle)
            {
                disposed = true;
                CloseBinding();
            }
        }
        base.Dispose(disposing);
    }
}

internal sealed class ScopeCommand(ScopeConnection connection, DbCommand inner) : DbCommand
{
    private bool disposed;
    private DbDataReader? reader;

    private DbCommand Checked
    {
        get
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            _ = connection.Session;
            return inner;
        }
    }

    [AllowNull] public override string CommandText { get => inner.CommandText; set => inner.CommandText = value; }
    public override int CommandTimeout { get => inner.CommandTimeout; set => inner.CommandTimeout = value; }
    public override CommandType CommandType { get => inner.CommandType; set => inner.CommandType = value; }
    public override bool DesignTimeVisible { get => inner.DesignTimeVisible; set => inner.DesignTimeVisible = value; }
    public override UpdateRowSource UpdatedRowSource { get => inner.UpdatedRowSource; set => inner.UpdatedRowSource = value; }
    protected override DbParameterCollection DbParameterCollection => inner.Parameters;
    protected override DbParameter CreateDbParameter() => inner.CreateParameter();
    protected override DbTransaction? DbTransaction { get => null; set { if (value != null) throw new NotSupportedException(); } }
    protected override DbConnection? DbConnection
    {
        get => connection;
        set { if (value != connection) throw new NotSupportedException("Cannot rebind a scoped command."); }
    }

    public override void Prepare() => Checked.Prepare();
    public override void Cancel() => inner.Cancel();
    public override int ExecuteNonQuery() => Checked.ExecuteNonQuery();
    public override object? ExecuteScalar() => Checked.ExecuteScalar();
    public override Task<int> ExecuteNonQueryAsync(CancellationToken token) => Checked.ExecuteNonQueryAsync(token);
    public override Task<object?> ExecuteScalarAsync(CancellationToken token) => Checked.ExecuteScalarAsync(token);
    protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) =>
        reader = Checked.ExecuteReader(ReaderBehavior(behavior));
    protected override async Task<DbDataReader> ExecuteDbDataReaderAsync(CommandBehavior behavior, CancellationToken token) =>
        reader = await Checked.ExecuteReaderAsync(ReaderBehavior(behavior), token).ConfigureAwait(false);

    private static CommandBehavior ReaderBehavior(CommandBehavior behavior)
    {
        if ((behavior & CommandBehavior.CloseConnection) != 0)
            throw new NotSupportedException("Dispose the scoped connection after its reader.");
        return behavior;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !disposed)
        {
            disposed = true;
            try { reader?.Dispose(); }
            finally
            {
                connection.Forget(this);
                inner.Dispose();
            }
        }
        base.Dispose(disposing);
    }
}
