using System.Data.Common;
using System.Transactions;

namespace XASharp.SystemTransactions;

/// <summary>The participant middleware owns the physical session until it has voted.</summary>
internal sealed class ImportedBranchDataSource : DbDataSource
{
    private readonly AsyncLocal<Import?> current = new();
    public override string ConnectionString => string.Empty;
    protected override DbConnection CreateDbConnection() => new ScopeConnection(() =>
        (current.Value ?? throw new InvalidOperationException("No incoming transaction branch.")).Rent());

    internal Import Enter(DbConnection session)
    {
        if (current.Value != null || Transaction.Current != null)
            throw new InvalidOperationException("A transaction already owns this request.");
        return current.Value = new Import(this, session);
    }

    internal sealed class Import(ImportedBranchDataSource source, DbConnection session) : IDisposable
    {
        private readonly object gate = new();
        private bool open, used, sealedForPrepare, veto;
        private bool IsCurrent() => source.current.Value == this && Transaction.Current == null &&
            !Volatile.Read(ref sealedForPrepare);

        internal ScopeConnection.Binding Rent()
        {
            lock (gate)
            {
                if (!IsCurrent() || open || veto) throw new InvalidOperationException("The imported branch is unavailable.");
                used = open = true;
                return new(new ConnectionLease(session, () => { lock (gate) open = false; }),
                    IsCurrent, _ => { lock (gate) veto = true; });
            }
        }

        internal void Seal()
        {
            lock (gate)
            {
                Volatile.Write(ref sealedForPrepare, true);
                if (!used || open || veto)
                    throw new InvalidOperationException("The endpoint must use and release its imported connection before prepare.");
            }
        }

        public void Dispose()
        {
            lock (gate) Volatile.Write(ref sealedForPrepare, true);
            source.current.Value = null;
        }
    }
}
