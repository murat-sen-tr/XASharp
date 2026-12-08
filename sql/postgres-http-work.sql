-- Install after postgres-http-participant.sql. Retain the operation count across a lost prepare reply.
ALTER TABLE public.xa_http_request ADD COLUMN prepared_through integer CHECK (prepared_through > 0);
