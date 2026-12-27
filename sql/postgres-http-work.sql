-- Install after postgres-http-participant.sql. Retain the operation count across a lost prepare reply.
-- For another name, SET xasharp.request_table in the same session first.
DO $install$
DECLARE
    request text[] := string_to_array(coalesce(nullif(current_setting('xasharp.request_table', true), ''), 'public.xa_http_request'), '.');
BEGIN
    IF cardinality(request) <> 2 THEN
        RAISE EXCEPTION 'Name the XASharp tables as schema.table.';
    END IF;
    EXECUTE format($ddl$
        ALTER TABLE %1$I.%2$I ADD COLUMN prepared_through integer CHECK (prepared_through > 0)
    $ddl$, request[1], request[2]);
END
$install$;
