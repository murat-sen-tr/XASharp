-- Install alongside postgres-branch-outcomes.sql. Keep both for the full recovery window.
CREATE TABLE public.xa_http_request (
    branch_id uuid PRIMARY KEY,
    global_id uuid NOT NULL,
    request_hash bytea NOT NULL CHECK (octet_length(request_hash) = 32)
);
