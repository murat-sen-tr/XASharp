-- Install in each PostgreSQL participant database. Keep rows for the entire recovery window.
CREATE TABLE public.xa_branch_outcome (
    branch_id uuid PRIMARY KEY,
    global_id uuid NOT NULL,
    committed boolean NOT NULL
);
