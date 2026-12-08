using System.Data.Common;
using System.Diagnostics;

namespace XASharp.Samples.CrashRecovery;

// Fault injection belongs to the sample. The coordinator and the database adapters run unmodified.
internal sealed class CrashProbe(ITransactionResource inner, string? checkpoint) : ITransactionResource
{
    public string Key => inner.Key;
    public string RecoveryIdentity => inner.RecoveryIdentity;
    public ITransactionBranch Start(BranchId id, TimeSpan remaining)
    {
        if (Key == "sql")
        {
            Crash("before-sql-start");
            if (checkpoint == "hold-sql-registration")
            {
                Console.WriteLine($"Awaiting registration lock {id.GlobalId:N} {id.Qualifier:N}");
                Console.Out.Flush();
                if (Console.ReadLine() != "locked") throw new InvalidOperationException("Registration test barrier was not acquired.");
            }
        }
        return new Branch(this, inner.Start(id, remaining));
    }

    public void Resolve(BranchId id, Decision decision)
    {
        if (Key == "sql" && decision == Decision.Commit) Crash("commit-decided");
        inner.Resolve(id, decision);
        Crash(Key + "-delivered");
    }

    private void Crash(string here)
    {
        if (checkpoint == "hold-prepared" && here == "all-prepared")
        {
            Console.WriteLine("Holding prepared branches");
            Console.Out.Flush();
            Thread.Sleep(Timeout.Infinite);
        }
        if (checkpoint != here) return;
        Terminate(here);
    }

    internal static void Terminate(string here)
    {
        Console.WriteLine($"Crash checkpoint {here}");
        Console.Out.Flush();
        using var process = Process.GetCurrentProcess();
        process.Kill();
        Thread.Sleep(Timeout.Infinite);
    }

    private sealed class Branch(CrashProbe probe, ITransactionBranch inner) : ITransactionBranch
    {
        public DbConnection Connection => inner.Connection;
        public PrepareVote Prepare()
        {
            var vote = inner.Prepare();
            probe.Crash(probe.Key == "pg" ? "all-prepared" : "sql-prepared");
            return vote;
        }
        public void EndForRollback() => inner.EndForRollback();
        public void Dispose() => inner.Dispose();
    }
}
