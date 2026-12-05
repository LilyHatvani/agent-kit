-- AgentKit.Postgres schema (PostgreSQL 14 or later). Run it with the host's own migrator (AgentKit.Postgres's Migrator,
-- as a numbered script of its own, say). Read it from the package with PostgresSchema.ReadScript(). Every statement is
-- CREATE OR REPLACE or IF NOT EXISTS, so running it again changes nothing.
--
-- It creates:
--   fn_guard_append_only()   the append-only guard's trigger function; AppendOnly.GuardSql(table) attaches it
--   worker_cursor            one row per scheduled worker: its lease and its "done up to here" mark (WorkerLeases)
--
-- The migrator's own table (schema_migrations by default) is created by the migrator, not here: it has to exist
-- before any script runs.

-- -----------------------------------------------------------------------------------------------------------------
-- fn_guard_append_only: refuses DELETE, TRUNCATE and UPDATE on the table it guards.
--
-- The one UPDATE it lets through clears columns named in the trigger's arguments, and nothing else: the foreign key's
-- ON DELETE SET NULL, when the row a journal row points at is deleted. A named column must be a single-column foreign
-- key, and it may only go from a value to NULL while the row it pointed at no longer exists. Setting it to another
-- value, clearing it while that row still exists, or changing any other column in the same statement is refused.
--
-- Every refusal is SQLSTATE 23001 (restrict_violation), the message naming the table and the operation.
-- A trigger doesn't bind a role that can drop or disable it: pair it with REVOKE UPDATE, DELETE, TRUNCATE for the app's
-- role, and keep the table owned by another role (README, "Operational notes").
CREATE OR REPLACE FUNCTION fn_guard_append_only()
RETURNS trigger
LANGUAGE plpgsql
AS $$
DECLARE
    v_old     jsonb;
    v_new     jsonb;
    v_col     text;
    v_cleared boolean := false;
    v_ref     regclass;
    v_ref_col name;
    v_exists  boolean;
BEGIN
    -- TRUNCATE is a statement trigger: OLD and NEW are not assigned, so it is answered before either is read.
    IF TG_OP IN ('DELETE', 'TRUNCATE') THEN
        RAISE EXCEPTION '% is append-only: % refused', TG_TABLE_NAME, TG_OP USING ERRCODE = 'restrict_violation';
    END IF;

    v_old := to_jsonb(OLD);
    v_new := to_jsonb(NEW);

    -- TG_ARGV is NULL, not an empty array, for a trigger created with no arguments.
    FOREACH v_col IN ARRAY COALESCE(TG_ARGV, ARRAY[]::text[]) LOOP
        IF NOT (v_old ? v_col) THEN
            RAISE EXCEPTION '% is append-only: the guard names %, which is no column of it', TG_TABLE_NAME, v_col
                USING ERRCODE = 'restrict_violation';
        END IF;

        IF v_new -> v_col IS DISTINCT FROM v_old -> v_col THEN
            IF v_new -> v_col <> 'null'::jsonb THEN
                RAISE EXCEPTION '% is append-only: % may only be cleared', TG_TABLE_NAME, v_col
                    USING ERRCODE = 'restrict_violation';
            END IF;

            SELECT c.confrelid::regclass, ra.attname
              INTO v_ref, v_ref_col
              FROM pg_constraint c
              JOIN pg_attribute la ON la.attrelid = c.conrelid AND la.attnum = c.conkey[1]
              JOIN pg_attribute ra ON ra.attrelid = c.confrelid AND ra.attnum = c.confkey[1]
             WHERE c.conrelid = TG_RELID
               AND c.contype = 'f'
               AND cardinality(c.conkey) = 1
               AND la.attname = v_col
             LIMIT 1;
            IF v_ref IS NULL THEN
                RAISE EXCEPTION '% is append-only: % is no single-column foreign key, so it may not be cleared',
                    TG_TABLE_NAME, v_col USING ERRCODE = 'restrict_violation';
            END IF;

            EXECUTE format('SELECT EXISTS (SELECT 1 FROM %s r WHERE r.%I = ($1).%I)', v_ref, v_ref_col, v_col)
               INTO v_exists
              USING OLD;
            IF v_exists THEN
                RAISE EXCEPTION '% is append-only: % may only be cleared when the row it points at is deleted',
                    TG_TABLE_NAME, v_col USING ERRCODE = 'restrict_violation';
            END IF;
            v_cleared := true;
        END IF;

        v_old := v_old - v_col;
        v_new := v_new - v_col;
    END LOOP;

    IF NOT v_cleared OR v_old IS DISTINCT FROM v_new THEN
        RAISE EXCEPTION '% is append-only: UPDATE refused', TG_TABLE_NAME USING ERRCODE = 'restrict_violation';
    END IF;

    RETURN NEW;
END;
$$;

COMMENT ON FUNCTION fn_guard_append_only() IS
    'AgentKit.Postgres append-only guard. Refuses DELETE, TRUNCATE and every UPDATE except one that only clears columns named in TG_ARGV, each a single-column foreign key whose referenced row is gone (ON DELETE SET NULL). SQLSTATE 23001.';

-- -----------------------------------------------------------------------------------------------------------------
-- worker_cursor: one row per scheduled worker (WorkerLeases). A process runs a tick only after winning the row: under a
-- per-key try-lock it leases the window (cursor_at, claimed_to] to a fresh claim id until lease_until, and every
-- other process skips while the lease lives. cursor_at moves only when that claim finishes; a released claim, or one
-- whose process died, leaves it, so the next claim covers the same window again. All times are database time.
-- Rows are never deleted; a retired worker leaves one row.
CREATE TABLE IF NOT EXISTS worker_cursor (
    worker_key      text PRIMARY KEY,
    cursor_at       timestamptz NOT NULL,   -- the end of the last window a process finished
    claim_id        uuid,                   -- the live (or abandoned) claim, NULL when none
    claimed_to      timestamptz,            -- the claim's window end; becomes cursor_at on finish
    lease_until     timestamptz,            -- until then no other process claims
    last_claimed_at timestamptz,            -- when the last window was claimed (the minimum-age clock)
    updated_at      timestamptz NOT NULL DEFAULT now(),
    CHECK ((claim_id IS NULL) = (lease_until IS NULL))
);
