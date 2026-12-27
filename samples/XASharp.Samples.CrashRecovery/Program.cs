using System.Data;
using Microsoft.Data.SqlClient;
using Npgsql;
using XASharp;
using XASharp.PostgreSql;
using XASharp.Samples.CrashRecovery;
using XASharp.SqlServer;

if (args.Length < 2 || args[0] is not ("write" or "write-last" or "recover"))
    throw new ArgumentException("Use write <journal> <marker-guid> [crash-point], write-last <journal> <marker-guid> <sql|pg> [crash-point], or recover <journal>.");

var sql = Environment.GetEnvironmentVariable("SQLCLIENT_XA_TEST_CONNECTION");
var pg = Environment.GetEnvironmentVariable("SQLCLIENT_XA_POSTGRES_CONNECTION");
if (new SqlConnectionStringBuilder(sql).InitialCatalog != "SqlClientXaTest" ||
    new NpgsqlConnectionStringBuilder(pg).Database != "sqlclient_xa_test")
    throw new InvalidOperationException("Configure both dedicated test databases.");

if (args[0] == "write-last")
{
    if (args.Length is < 4 or > 5) throw new ArgumentException("Supply a marker GUID and the last resource.");
    LastResourceWriter.Run(args[1], Guid.Parse(args[2]), args[3], args.ElementAtOrDefault(4), sql!, pg!);
    return;
}

var checkpoint = args.Length == 4 ? args[3] : null;
if (checkpoint is not (null or "before-sql-start" or "hold-sql-registration" or "before-prepare" or "sql-prepared" or "all-prepared" or "hold-prepared" or "commit-decided" or "sql-delivered" or "pg-delivered"))
    throw new ArgumentException("Unknown crash checkpoint.");

var (sqlServer, postgres) = (new SqlServerResource("sql", sql!), new PostgresResource("pg", pg!));
// Recovery needs the adapters themselves: a last resource is asked for its outcome, which the probe does not offer.
IRecoverableResource[] resources = args[0] == "recover"
    ? [sqlServer, postgres] : [new CrashProbe(sqlServer, checkpoint), new CrashProbe(postgres, checkpoint)];
using var coordinator = new TransactionCoordinator(args[1], resources, createJournalIfMissing: args[0] == "write");
if (args[0] == "recover")
{
    foreach (var result in coordinator.RecoverPending())
    {
        Console.WriteLine($"{result.Status.Id} {result.Status.Decision} complete={result.Status.Complete}");
        foreach (var error in result.Errors) Console.Error.WriteLine(error);
        if (!result.Status.Complete) Environment.ExitCode = 1;
    }
    return;
}
if (args.Length is < 3 or > 4) throw new ArgumentException("Supply a unique marker GUID.");
var marker = Guid.Parse(args[2]);
using var transaction = coordinator.Begin(checkpoint is "before-prepare" or "sql-prepared" or "hold-sql-registration" ? TimeSpan.FromSeconds(15) : TimeSpan.FromMinutes(2));
using var ambient = transaction.Enter();
Console.WriteLine($"Transaction {transaction.Id}");
Insert(coordinator, "sql", "INSERT dbo.SqlClientXaProbe (Id) VALUES (@marker)", marker);
Insert(coordinator, "pg", "INSERT INTO public.sqlclient_xa_probe (id) VALUES (@marker)", marker);
if (checkpoint == "before-prepare") CrashProbe.Terminate(checkpoint);
transaction.Commit();
Console.WriteLine($"Committed {transaction.Id}");

static void Insert(TransactionCoordinator coordinator, string resource, string sql, Guid marker)
{
    using var lease = coordinator.Rent(resource);
    using var cmd = lease.Connection.CreateCommand();
    cmd.CommandText = sql;
    var parameter = cmd.CreateParameter();
    parameter.ParameterName = "marker";
    parameter.DbType = DbType.Guid;
    parameter.Value = marker;
    cmd.Parameters.Add(parameter);
    cmd.ExecuteNonQuery();
}
