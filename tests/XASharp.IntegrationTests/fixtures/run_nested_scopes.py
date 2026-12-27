"""Run the nested scope tests on disposable Linux SQL Server and PostgreSQL instances."""
import os
import secrets
import subprocess
import argparse
import tempfile
import time
import xml.etree.ElementTree as ET
from pathlib import Path


PROJECT = Path(__file__).resolve().parents[1]
ROOT = PROJECT.parents[1]
SQL_IMAGE = "mcr.microsoft.com/mssql/server:2025-CU9-ubuntu-24.04"
PG_IMAGE = "postgres:18.3"
SDK_IMAGE = "mcr.microsoft.com/dotnet/sdk:10.0"

# Each tuple describes one catalog, its dedicated writer, and its three-unit order fixture.
SQL_DATABASES = [
    ("orders", "SqlXaOrdersTest", "xa_orders", "requested int DEFAULT 0 NOT NULL, reserved int DEFAULT 0 NOT NULL, shipped int DEFAULT 0 NOT NULL"),
    ("billing", "SqlXaBillingTest", "xa_billing", "gross int DEFAULT 0 NOT NULL, discount int DEFAULT 0 NOT NULL, paid int DEFAULT 0 NOT NULL"),
]
PG_DATABASES = [
    ("stock", "sqlxa_stock_test", "xa_stock", "available int DEFAULT 10 NOT NULL, reserved int DEFAULT 0 NOT NULL, packed int DEFAULT 0 NOT NULL, shipped int DEFAULT 0 NOT NULL"),
    ("ledger", "sqlxa_ledger_test", "xa_ledger", "receivable int DEFAULT 0 NOT NULL CONSTRAINT ledger_receivable_nonnegative CHECK (receivable >= 0), cash int DEFAULT 0 NOT NULL, postings int DEFAULT 0 NOT NULL"),
]


def password():
    return "Xa!9" + secrets.token_hex(24)


def run(*args, variables=None, **kwargs):
    return subprocess.run(args, env={**os.environ, **(variables or {})}, text=True, check=True, **kwargs)


def wait_ready(container, args, variables):
    deadline = time.monotonic() + 120
    while time.monotonic() < deadline:
        try:
            run(*args, variables=variables, capture_output=True, timeout=6)
            return
        except (subprocess.CalledProcessError, subprocess.TimeoutExpired):
            time.sleep(1)
    raise RuntimeError(f"Database in {container} did not become ready")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--http-services", action="store_true", help="Run the two-process HTTP participant scenarios.")
    parser.add_argument("--custom-tables", action="store_true", help="Install the HTTP participant's tables under another schema.")
    options = parser.parse_args()
    http_services = options.http_services
    if options.custom_tables and not http_services:
        parser.error("--custom-tables applies to --http-services")
    if os.environ.get("ACCEPT_EULA") != "Y":
        raise SystemExit("Set ACCEPT_EULA=Y to accept the SQL Server Developer container license.")
    run("dotnet", "build", str(PROJECT), "-c", "Release", "-m:1", "--nologo")
    name = "sqlxa-nested-" + secrets.token_hex(6)
    sql, pg = name + "-sql", name + "-pg"
    sa = password()
    sql_admin = {"SQLCMDPASSWORD": sa}
    pg_admin = {"PGPASSWORD": password()}
    sqlcmd = ["docker", "exec", "-i", "-e", "SQLCMDPASSWORD", sql, "/opt/mssql-tools18/bin/sqlcmd", "-S", "localhost", "-U", "sa", "-C", "-l", "3", "-b", "-t", "45"]
    psql = ["docker", "exec", "-i", "-e", "PGPASSWORD", pg, "psql", "-h", "127.0.0.1", "-v", "ON_ERROR_STOP=1", "-U", "postgres"]
    client = {"SQLCLIENT_XA_TESTS": "1", "SQLCLIENT_XA_NESTED_TESTS": "1"}
    if http_services:
        client["SQLCLIENT_XA_HTTP_TESTS"] = "1"
    if options.custom_tables:
        client["XA_LEDGER_SCHEMA"] = "xa_ops"
    containers = []
    run("docker", "network", "create", "--internal", name)
    try:
        run("docker", "run", "-d", "--platform=linux/amd64", "--network", name, "--name", sql, "--hostname", sql,
            "-e", "ACCEPT_EULA", "-e", "MSSQL_PID=Developer", "-e", "MSSQL_SA_PASSWORD",
            "-e", "MSSQL_RPC_PORT=135", "-e", "MSSQL_DTC_TCP_PORT=51999", SQL_IMAGE,
            variables={"MSSQL_SA_PASSWORD": sa})
        containers.append(sql)
        run("docker", "run", "-d", "--network", name, "--name", pg, "-e", "POSTGRES_PASSWORD", PG_IMAGE,
            "-c", "max_prepared_transactions=16", variables={"POSTGRES_PASSWORD": pg_admin["PGPASSWORD"]})
        containers.append(pg)
        wait_ready(sql, sqlcmd + ["-Q", "SELECT 1"], sql_admin)
        wait_ready(pg, psql + ["-d", "postgres", "-c", "SELECT 1"], pg_admin)
        run(*sqlcmd, variables=sql_admin, input="EXEC master.dbo.sp_sqljdbc_xa_install;\n")
        for key, database, login, columns in SQL_DATABASES:
            pwd = password()
            run(*sqlcmd, variables=sql_admin, input=f"""
USE master;
CREATE LOGIN {login} WITH PASSWORD=N'{pwd}';
CREATE USER {login} FOR LOGIN {login};
ALTER ROLE SqlJDBCXAUser ADD MEMBER {login};
GO
CREATE DATABASE {database};
GO
ALTER DATABASE {database} SET READ_COMMITTED_SNAPSHOT ON;
GO
USE {database};
GO
{(ROOT / 'sql/branch-outcomes.sql').read_text()}
GO
CREATE USER {login} FOR LOGIN {login};
CREATE TABLE dbo.{key} (run_id uniqueidentifier PRIMARY KEY, {columns});
GRANT SELECT, INSERT, UPDATE, DELETE ON dbo.{key} TO {login};
GRANT SELECT, INSERT ON dbo.XaBranchRegistration TO {login};
GRANT SELECT, INSERT ON dbo.XaBranchCommit TO {login};
""")
            client[f"SQLCLIENT_XA_NESTED_{key.upper()}"] = f"Server=tcp:{sql},1433;Database={database};User ID={login};Password={pwd};Encrypt=True;TrustServerCertificate=True;Connect Timeout=5"
        for key, database, login, columns in PG_DATABASES:
            pwd = password()
            custom = options.custom_tables and key == "ledger"
            outcome, request, reply = (f"xa_ops.{table}" if custom else f"public.xa_{default}"
                for table, default in (("outcome", "branch_outcome"), ("request", "http_request"), ("reply", "http_reply")))
            names = f"CREATE SCHEMA xa_ops; GRANT USAGE ON SCHEMA xa_ops TO {login};\n" if custom else ""
            settings = (f"SET xasharp.outcome_table='{outcome}'; SET xasharp.request_table='{request}'; SET xasharp.reply_table='{reply}';\n"
                if custom else "")
            run(*psql, "-d", "postgres", variables=pg_admin, input=f"""
CREATE ROLE {login} LOGIN PASSWORD '{pwd}';
CREATE DATABASE {database};
REVOKE CONNECT ON DATABASE {database} FROM PUBLIC;
GRANT CONNECT ON DATABASE {database} TO {login};
""")
            run(*psql, "-d", database, variables=pg_admin, input=f"""
{names}{settings}{(ROOT / 'sql/postgres-branch-outcomes.sql').read_text()}
CREATE TABLE public.{key} (run_id uuid PRIMARY KEY, {columns});
GRANT SELECT, INSERT, UPDATE, DELETE ON public.{key} TO {login};
GRANT SELECT, INSERT ON {outcome} TO {login};
""")
            client[f"SQLCLIENT_XA_NESTED_{key.upper()}"] = f"Host={pg};Database={database};Username={login};Password={pwd};Timeout=5"
            if http_services and key == "ledger":
                run(*psql, "-d", database, variables=pg_admin,
                    input=settings + (ROOT / "sql/postgres-http-participant.sql").read_text()
                    + (ROOT / "sql/postgres-http-replies.sql").read_text()
                    + (ROOT / "sql/postgres-http-work.sql").read_text()
                    + f"\nGRANT SELECT, INSERT ON {request} TO {login};"
                    + f"\nGRANT UPDATE (prepared_through) ON {request} TO {login};"
                    + f"\nGRANT SELECT, INSERT, UPDATE ON {reply} TO {login};")
        output = PROJECT / "bin/Release/net10.0"
        with tempfile.TemporaryDirectory(prefix="sqlxa-nested-results-") as results:
            run("docker", "run", "--rm", "--network", name, "-v", f"{output}:/tests:ro", "-v", f"{results}:/results",
                *(arg for key in client for arg in ("-e", key)), SDK_IMAGE, "dotnet", "vstest",
                f"/tests/{PROJECT.name}.dll", "/TestCaseFilter:FullyQualifiedName~." + ("HttpServiceTests." if http_services else "NestedScopeTests."),
                "/Logger:console;verbosity=normal", "/ResultsDirectory:/results", "/Logger:trx;LogFileName=nested.trx", variables=client)
            cases = ET.parse(Path(results) / "nested.trx").findall(".//{*}UnitTestResult")
            expected = 7 if http_services else 3
            if len(cases) != expected or any(case.get("outcome") != "Passed" for case in cases):
                raise RuntimeError(f"Expected all {expected} selected integration cases to run and pass")
        run(*sqlcmd, variables=sql_admin, input="""
DECLARE @s int,@e nvarchar(4000),@v nvarchar(4000),@x varbinary(8000);
EXEC master..xp_sqljdbc_xa_init_ex @s OUT,@e OUT,@v OUT;
IF COALESCE(@s,0)<>0 OR NULLIF(RTRIM(@e),N'') IS NOT NULL THROW 51001,'XA initialization failed',1;
EXEC master..xp_sqljdbc_xa_recover @s OUT,@e OUT,25165824,@x OUT;
IF COALESCE(@s,0)<>0 OR NULLIF(RTRIM(@e),N'') IS NOT NULL OR @x IS NULL OR DATALENGTH(@x)<>0 THROW 51002,'Unexpected XA recovery result',1;
IF EXISTS (SELECT 1 FROM SqlXaOrdersTest.dbo.orders) OR EXISTS (SELECT 1 FROM SqlXaBillingTest.dbo.billing) THROW 51003,'Unexpected order or billing rows',1;
""")
        for key, database, _, _ in PG_DATABASES:
            run(*psql, "-d", database, variables=pg_admin, input=f"""
DO $$ BEGIN
    IF EXISTS (SELECT FROM pg_prepared_xacts) OR EXISTS (SELECT FROM public.{key}) THEN
        RAISE EXCEPTION 'Unexpected prepared branch or business rows';
    END IF;
END $$;
""")
    finally:
        try:
            if containers:
                run("docker", "rm", "-fv", *containers)
        finally:
            run("docker", "network", "rm", name)


if __name__ == "__main__":
    main()
