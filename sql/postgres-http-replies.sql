-- Install after postgres-http-participant.sql for middleware-backed business routes.
-- For other names, SET xasharp.request_table and xasharp.reply_table in the same session first.
DO $install$
DECLARE
    request text[] := string_to_array(coalesce(nullif(current_setting('xasharp.request_table', true), ''), 'public.xa_http_request'), '.');
    reply text[] := string_to_array(coalesce(nullif(current_setting('xasharp.reply_table', true), ''), 'public.xa_http_reply'), '.');
BEGIN
    IF cardinality(request) <> 2 OR cardinality(reply) <> 2 THEN
        RAISE EXCEPTION 'Name the XASharp tables as schema.table.';
    END IF;
    EXECUTE format($ddl$
        CREATE TABLE %3$I.%4$I (
            branch_id uuid PRIMARY KEY REFERENCES %1$I.%2$I(branch_id),
            status integer NOT NULL CHECK (status BETWEEN 200 AND 299),
            content_type text NOT NULL,
            body bytea NOT NULL CHECK (octet_length(body) <= 65536)
        )
    $ddl$, request[1], request[2], reply[1], reply[2]);
END
$install$;
