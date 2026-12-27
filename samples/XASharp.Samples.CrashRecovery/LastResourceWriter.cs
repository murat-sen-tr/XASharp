using System.Data;
using System.Data.Common;
using Microsoft.Data.SqlClient;
using Npgsql;
using XASharp.PostgreSql;
using XASharp.SqlServer;

namespace XASharp.Samples.CrashRecovery;

// One database starts with an ordinary local transaction. The other joins later as a prepared branch.
internal static class LastResourceWriter
{
    internal static void Run(string journal, Guid marker, string last, string? checkpoint, string sql, string pg)
    {
        if (last is not ("sql" or "pg")) throw new ArgumentException("Choose sql or pg as the last resource.");
        if (checkpoint is not (null or "before-prepare" or "prepared" or "committed" or "decided"))
            throw new ArgumentException("Unknown crash checkpoint.");
        using DbConnection connection = last == "sql"
            ? new SqlConnection(new SqlConnectionStringBuilder(sql) { Enlist = false }.ConnectionString)
            : new NpgsqlConnection(new NpgsqlConnectionStringBuilder(pg) { Enlist = false }.ConnectionString);
        connection.Open();
        var local = connection.BeginTransaction();
        Insert(connection, local, last, marker);

        using var coordinator = new TransactionCoordinator(journal, new IRecoverableResource[]
        {
            new Probe(new SqlServerResource("sql", sql), checkpoint), new Probe(new PostgresResource("pg", pg), checkpoint)
        });
        using var tx = coordinator.Begin(Guid.NewGuid(), TimeSpan.FromMinutes(2), IsolationLevel.ReadCommitted);
        Console.WriteLine($"Transaction {tx.Id}");
        tx.EnlistLast(last, connection, local);
        string other = last == "sql" ? "pg" : "sql";
        using (var lease = tx.Rent(other)) Insert(lease.Connection, null, other, marker);
        if (checkpoint == "before-prepare") CrashProbe.Terminate(checkpoint);
        tx.Commit();
        Console.WriteLine($"Committed {tx.Id}");
    }

    private static void Insert(DbConnection connection, DbTransaction? local, string resource, Guid marker)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = local;
        cmd.CommandText = resource == "sql" ? "INSERT dbo.SqlClientXaProbe (Id) VALUES (@marker)" : "INSERT INTO public.sqlclient_xa_probe (id) VALUES (@marker)";
        var parameter = cmd.CreateParameter();
        parameter.ParameterName = "marker";
        parameter.DbType = DbType.Guid;
        parameter.Value = marker;
        cmd.Parameters.Add(parameter);
        cmd.ExecuteNonQuery();
    }

    private sealed class Probe(IRecoverableResource inner, string? checkpoint) : IIsolatedTransactionResource, ILastResource
    {
        private readonly IIsolatedTransactionResource branch = (IIsolatedTransactionResource)inner;
        private readonly ILastResource last = (ILastResource)inner;
        public string Key => inner.Key;
        public string RecoveryIdentity => inner.RecoveryIdentity;
        public ITransactionBranch Start(BranchId id, TimeSpan remaining) => branch.Start(id, remaining);
        public ITransactionBranch Start(BranchId id, TimeSpan remaining, IsolationLevel isolation) => branch.Start(id, remaining, isolation);
        public void Attach(BranchId id, DbConnection connection, DbTransaction transaction) => last.Attach(id, connection, transaction);
        public Decision Confirm(BranchId id) => last.Confirm(id);

        public void Commit(BranchId id, DbConnection connection, DbTransaction transaction)
        {
            Crash("prepared");
            last.Commit(id, connection, transaction);
            Crash("committed");
        }

        public void Resolve(BranchId id, Decision decision)
        {
            if (decision == Decision.Commit) Crash("decided");
            inner.Resolve(id, decision);
        }

        private void Crash(string here)
        {
            if (checkpoint == here) CrashProbe.Terminate(here);
        }
    }
}
