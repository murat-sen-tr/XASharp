-- Install in each PostgreSQL participant database. Keep rows for the entire recovery window.
-- For another name, create the schema and run SET xasharp.outcome_table = 'ops.xa_branch_outcome' in the same session first.
DO $install$
DECLARE
    outcome text[] := string_to_array(coalesce(nullif(current_setting('xasharp.outcome_table', true), ''), 'public.xa_branch_outcome'), '.');
BEGIN
    IF cardinality(outcome) <> 2 THEN
        RAISE EXCEPTION 'Name the XASharp tables as schema.table.';
    END IF;
    EXECUTE format($ddl$
        CREATE TABLE %1$I.%2$I (
            branch_id uuid PRIMARY KEY,
            global_id uuid NOT NULL,
            committed boolean NOT NULL
        )
    $ddl$, outcome[1], outcome[2]);
END
$install$;
