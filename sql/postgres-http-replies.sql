-- Install after postgres-http-participant.sql for middleware-backed business routes.
CREATE TABLE public.xa_http_reply (
    branch_id uuid PRIMARY KEY REFERENCES public.xa_http_request(branch_id),
    status integer NOT NULL CHECK (status BETWEEN 200 AND 299),
    content_type text NOT NULL,
    body bytea NOT NULL CHECK (octet_length(body) <= 65536)
);
