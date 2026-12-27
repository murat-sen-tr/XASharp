-- Install alongside postgres-branch-outcomes.sql. Keep both for the full recovery window.
-- For another name, SET xasharp.request_table in the same session first.
DO $install$
DECLARE
    request text[] := string_to_array(coalesce(nullif(current_setting('xasharp.request_table', true), ''), 'public.xa_http_request'), '.');
BEGIN
    IF cardinality(request) <> 2 THEN
        RAISE EXCEPTION 'Name the XASharp tables as schema.table.';
    END IF;
    EXECUTE format($ddl$
        CREATE TABLE %1$I.%2$I (
            branch_id uuid PRIMARY KEY,
            global_id uuid NOT NULL,
            request_hash bytea NOT NULL CHECK (octet_length(request_hash) = 32)
        )
    $ddl$, request[1], request[2]);
END
$install$;
