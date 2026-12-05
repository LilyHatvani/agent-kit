# AgentKit.Postgres

Three PostgreSQL pieces a service needs once it has a log, a timer and more than one process: an append-only guard,
worker-cursor leases and a run-once migrator. Lifted from Relay (`Database/Migrator.cs`, `Database/WorkerLease.cs`,
migration 0001's event guard), which had lifted the guard and the lease from Echo of Dreams; where the two had drifted
apart, the package takes the stronger behaviour of each (listed below).

## Contract

### Append-only guard

```csharp
// In a migration, after the table and the package schema:
AppendOnly.GuardSql("event");                                  // every UPDATE refused
AppendOnly.GuardSql("subscription_events", "user_id");         // user_id may be cleared by ON DELETE SET NULL
```

- **Refuses DELETE, TRUNCATE and UPDATE**, whoever sends them, with SQLSTATE `23001` (`AppendOnly.RefusedSqlState`)
  and a message naming the table and the operation. An UPDATE that changes nothing is still refused.
- **Clear-only columns.** The one UPDATE let through clears columns the guard names, and nothing else: a foreign key's
  `ON DELETE SET NULL` when the row a journal row points at is deleted. A named column must be a single-column foreign
  key; it may only go from a value to NULL, and only once the row it pointed at no longer exists. Pointing it
  elsewhere, clearing it while that row exists, or changing any other column in the same statement is refused. A named
  column the table doesn't have makes every UPDATE refuse, rather than being ignored.
- `GuardSql` emits `CREATE OR REPLACE TRIGGER` (a row trigger `<table>_append_only` before UPDATE or DELETE, a statement
  trigger `<table>_no_truncate` before TRUNCATE), so it is safe in a replayed migration too.

### Worker-cursor leases

```csharp
var leases = new WorkerLeases(dataSource);                     // table worker_cursor, or name your own

var claim = await leases.ClaimAsync("moderation_webhook", new LeaseOptions { Lease = interval, MinAge = interval * 0.9 });
if (!claim.Won) return;                                        // Held, NotDue or NothingNew: skip this tick
try
{
    var rows = await ReadNewAsync(claim.WindowFrom!.Value, claim.WindowTo!.Value);   // (from, to]
    if (!await leases.FinishAsync("moderation_webhook", claim.ClaimId!.Value))     // the mark moves to `to`
        return;                                                // lost the lease: the next holder posts this window
    await PostAsync(rows);
}
catch
{
    await leases.ReleaseAsync("moderation_webhook", claim.ClaimId!.Value, CancellationToken.None);
    throw;
}
```

- **One holder at a time.** A claim takes a per-key try-lock (a second claimer skips at once, never waits behind the
  first), then leases the window to a fresh claim id until `LeaseUntil`. Every other process gets `Held` while the lease
  lives. A process that dies mid-tick holds the worker off for at most `Lease`; the next claim after it takes over the
  same window.
- **Outcomes, not exceptions.** `ClaimAsync` answers `LeaseClaim` with `Status` `Claimed`, `Held`, `NotDue` (claimed
  less than `MinAge` ago) or `NothingNew` (the held-back end isn't after the mark). `FinishAsync` and `ReleaseAsync`
  answer false when the claim no longer holds the window (released, or taken over after its lease ran out): a claim
  that lost its lease can neither move the mark nor drop the new holder's lease. A database failure throws.
- **The mark moves only on finish.** `FinishAsync` sets `cursor_at` to the window's end. `ReleaseAsync` leaves it and
  resets the minimum-age clock, so the window is claimed again at once. A poller that must post at most once finishes
  *before* its first send; one that must never miss finishes after.
- **First claim anywhere** creates the row at `now()` and wins an empty window (`WindowFrom == WindowTo`): a lease-only
  worker runs its first tick, a poller reads nothing old.
- **Database time only.** Every time is the database's `now()`, so replicas with drifting clocks share one clock.
- **Late commits.** A row's timestamp is its writer's transaction start, so a row dated inside a window can commit after
  the window was read. The window ends before the oldest transaction still open on this database, and at least a second
  before now, but never more than `MaxHold` (default 10 minutes) before now. A transaction whose start can't be seen
  (any session of another role, even an idle one, when the app's role lacks `pg_read_all_stats`; activity tracking
  off; a prepared transaction) holds it the whole `MaxHold`, so grant the app's role `pg_read_all_stats`, or an open
  psql or monitoring session as the owner keeps every poller `MaxHold` behind. `MaxHold = TimeSpan.Zero` turns the
  hold off, for a worker that needs only the lease (its tick reads state, not "what is new since").

### Run-once migrator

```csharp
// csproj: <EmbeddedResource Include="Migrations\*.sql" LogicalName="migrations/%(Filename)%(Extension)" />
var scripts = MigrationScript.FromEmbeddedResources(typeof(Program).Assembly, "migrations/");   // throws when none match
await Migrator.RunAsync(ownerConnectionString, scripts, new MigratorOptions
{
    LockTimeout = TimeSpan.FromSeconds(5),       // per attempt, per script
    LockRetryFor = TimeSpan.FromMinutes(2),      // retry a script that timed out on a lock, until then
    AfterScripts = (conn, ct) => GrantAsync(conn, ct),
});
```

- **Each script once**, in the order given (`FromEmbeddedResources` orders by name, ordinally: zero-pad the numbers),
  each in its own transaction together with the row that records it in `schema_migrations`. A script is applied and
  recorded whole, or not at all.
- **A failed script** throws `MigrationFailedException` naming it (`Script`), the database's error inside. Scripts
  before it stay applied; it and every script after it are unapplied, and the next start begins with it.
- **One migrator at a time.** A session-level advisory lock (`LockKey`, default `MigratorOptions.DefaultLockKey`)
  keeps two processes from migrating at once: the second waits, with no time limit, then finds the scripts applied.
  The migrator opens its own unpooled connection, so a cancelled or failed start never leaves the lock on a pooled
  session.
- **Bounded lock waits.** `LockTimeout` bounds how long one attempt of a script waits for a table lock (`SET LOCAL
  lock_timeout`), so a script queued behind a long transaction doesn't block every query on its table. A timed-out
  attempt rolls back whole; `LockRetryFor` tries it again with backoff until then. The wait for the advisory lock
  itself isn't bounded by either.
- **No command timeout** by default: Npgsql's 30 s would end the wait behind another process's migrations, or a long
  backfill, part way. `CommandTimeout` sets one for a host that wants its start to give up. A timeout or a lost
  connection is a `MigrationFailedException` like any other failure.
- **`AfterScripts`** runs on every start, on the migrator's connection, still under the lock: grants, the app's role,
  seed rows.
- Two scripts with one name are refused before anything runs.

## Schema

`PostgresSchema.ReadScript()` (PostgreSQL 14 or later): the guard's trigger function `fn_guard_append_only()` and the
table `worker_cursor (worker_key, cursor_at, claim_id, claimed_to, lease_until, last_claimed_at, updated_at)`. Every
statement is `CREATE OR REPLACE` or `IF NOT EXISTS`; run it as one of your migrations. The migrator creates its own
table, `schema_migrations (name text PRIMARY KEY, applied_at timestamptz)`, before any script runs.

## Operational notes

- **A trigger binds only roles that can't remove it.** The table's owner (and a superuser) can disable the trigger,
  drop it, or skip it with `session_replication_role = replica`. Serve the app as a role that doesn't own the guarded
  table, and pair the guard with `REVOKE UPDATE, DELETE, TRUNCATE ON <table> FROM <app role>`: the grant refuses first,
  the trigger catches what a grant can't (an owner's slip, a migration).
- **The migrator needs a direct connection** with DDL rights, never a transaction-pooling proxy (PgBouncer in
  transaction mode): the advisory lock belongs to the session.
- **Scripts run inside a transaction.** No `BEGIN`/`COMMIT` of their own, and nothing PostgreSQL refuses in one:
  `CREATE INDEX CONCURRENTLY`, `ALTER TYPE … ADD VALUE` used in the same script, `VACUUM`. Never rename or edit an
  applied script: the name is what is recorded, and an edit never runs.
- **Lease length.** Longer than a tick takes. A tick that may run longer renews nothing: it loses the lease, and
  another process may start the same window; its finish then answers false.
- **The app role** needs SELECT, INSERT and UPDATE on `worker_cursor`; it never deletes a row. A retired worker leaves
  one row.
- **What the hold reads.** It reads `pg_stat_activity` and `pg_prepared_xacts` once per claim; it never reads statement
  text.

## Relay and Echo of Dreams: where they differed

| Piece | Relay | Echo of Dreams | The package |
| --- | --- | --- | --- |
| Guard | refuses UPDATE, DELETE and TRUNCATE | refuses UPDATE and DELETE, no TRUNCATE trigger; columns named in the trigger may only be cleared (`ON DELETE SET NULL`), user columns only once the `users` row is gone; an UPDATE changing nothing passes | Relay's three refusals plus EoD's clear-only columns, generalised: any single-column foreign key, cleared only once the referenced row is gone (EoD's `users` lookup is product-specific and dropped). A no-op UPDATE is refused |
| Lease clock | the app's `TimeProvider`, passed in | the database's `now()` | database time |
| Lease concurrency | one conditional UPDATE | a per-key try-lock, then the row `FOR UPDATE` | EoD's try-lock |
| Claim id | made by the caller | made by the database | made by the package |
| First claim | runs the tick | creates the row, hands out nothing | runs the tick with an empty window: both behaviours from one outcome |
| Window end | the claim's clock | held behind the oldest open transaction, capped by `p_max_hold` | EoD's hold (`MaxHold`), off with `TimeSpan.Zero` |
| Finish / release | no answer | true when the claim still held | true / false |
| Migrations | run-once, `schema_migrations`, a session advisory lock, a `lock_timeout` per migration that fails the deploy | replays every file of `v1_run_all.sql` on every deploy, no lock; DDL waits through `fn_ddl_with_lock_retry` (short attempts within a budget) | Relay's run-once with EoD's retry idea: `LockTimeout` per attempt, `LockRetryFor` budget |
| Migration lock leak | unlocks with the caller's token on a pooled connection | — | its own unpooled connection; unlock never cancelled |

## Moving over

### Relay

- **Migrator.** Replace `Database/Migrator.cs`'s loop with `Migrator.RunAsync(connectionString,
  MigrationScript.FromEmbeddedResources(asm, "migrations/"), new MigratorOptions { LockKey = 0x52454C41_594D4947,
  LockTimeout = lockTimeout, AfterScripts = (conn, ct) => { EnsureRole…; Grant…; SeedAgents… } })`. Keep Relay's lock key
  so a replica still on the old code and one on the package never migrate at once during the deploy overlap. The
  table (`schema_migrations`) and the script names are unchanged, so nothing reapplies. `LockRetryFor` is new and
  optional; without it a lock timeout still fails the start, as now. `DeploymentConfigTests`' migrator tests then
  test the package through Relay's options.
- **Guard.** Migration 0001's `fn_event_guard_append_only` and its two triggers keep working as they are. To adopt
  the package's function, a new migration runs `PostgresSchema.ReadScript()` and `AppendOnly.GuardSql("event")`, then
  drops `trg_event_append_only`, `trg_event_no_truncate` and `fn_event_guard_append_only()` in the same migration (one
  transaction: the table is never unguarded). Errors change from SQLSTATE `P0001` to `23001`:
  `GateAndInvariantTests` expects `P0001` for the owner's UPDATE, DELETE and TRUNCATE and changes with it. Keep the
  `REVOKE` in the grants.
- **Lease.** `worker_cursor` has the package's shape already; the package script's `CREATE TABLE IF NOT EXISTS` leaves
  Relay's table, and its stricter key check, alone. Replace `Database/WorkerLease.cs` with `WorkerLeases`:
  `TryClaimAsync` becomes `ClaimAsync(key, new LeaseOptions { Lease = …, MinAge = minAge ?? TimeSpan.Zero, MaxHold =
  TimeSpan.Zero })` (`MaxHold` zero: the rules and the link checker read state, not "new since"), `FinishAsync(release:
  false)` becomes `FinishAsync(key, claim.ClaimId)`, `release: true` becomes `ReleaseAsync`. What changes: the claim id
  comes back from the claim instead of going in, and the lease and minimum age run on database time, not the app's
  clock. `RulesTests.ATickAbandonedByADeadProcess…` advances the app clock past the lease; it sets `lease_until` in the
  past instead (or claims with a short lease). Relay never read `cursor_at`, so nothing else moves.

### Echo of Dreams

EoD adopts a package when it next touches that area (decision 0009); none of this is a refactor to do now.

- **Guard.** `fn_journal_guard_append_only` stays while journals clear `users` columns: its `users`-row check matches the
  package's foreign-key check only where those columns are declared foreign keys to `users`. A journal moving over
  gets `AppendOnly.GuardSql(table, columns…)` through `fn_ensure_trigger` (EoD's replay runs in autocommit, and
  `CREATE OR REPLACE TRIGGER` takes a lock on every replay), and gains the TRUNCATE refusal. A no-op UPDATE, which EoD
  lets through, is refused.
- **Lease.** `fn_claim_worker_cursor_window` / `fn_finish_…` / `fn_release_…` (functions/179) on `worker_cursors`
  (376) behave as `new WorkerLeases(dataSource, "worker_cursors")` with `MaxHold` = the poster's `p_max_hold`. The
  package's hold is a simplified `fn_echo_open_transactions` (the same session kinds, read inline), and the first claim
  returns an empty window rather than no row: a poster treats `WindowFrom == WindowTo` as nothing to post.
  `MaintenanceTaskBase` and `TickFailureGate` (how a failed tick logs and pages) stay EoD's.
- **Migrator.** Not applicable while EoD replays `v1_run_all.sql`; the package is run-once.
