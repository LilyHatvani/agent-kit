using Npgsql;

namespace AgentKit.Postgres;

/// <summary>How a claim came out.</summary>
public enum LeaseStatus
{
    /// <summary>This caller holds the lease: run the tick, then finish (or release) it by its claim id.</summary>
    Claimed,
    /// <summary>Another process holds a live lease, or is claiming this worker's window right now: skip this tick.</summary>
    Held,
    /// <summary>A window was claimed less than <see cref="LeaseOptions.MinAge"/> ago: skip this tick.</summary>
    NotDue,
    /// <summary>
    /// Nothing to hand out yet: the window's end, held behind the oldest open transaction (<see cref="LeaseOptions.MaxHold"/>),
    /// is not after the mark. Skip this tick; a later one gets the window.
    /// </summary>
    NothingNew,
}

/// <summary>
/// A claim's outcome. When <see cref="Status"/> is <see cref="LeaseStatus.Claimed"/>, the caller holds
/// <see cref="ClaimId"/> until <see cref="LeaseUntil"/> and owns the window (<see cref="WindowFrom"/>,
/// <see cref="WindowTo"/>]: the rows a "new since" poller reads. Otherwise every other member is null.
/// </summary>
/// <param name="Status">How the claim came out.</param>
/// <param name="ClaimId">The claim, to finish or release by.</param>
/// <param name="WindowFrom">Where the window starts (exclusive): the end of the last finished window.</param>
/// <param name="WindowTo">Where it ends (inclusive), in database time. Equal to <see cref="WindowFrom"/> on a worker's first claim anywhere.</param>
/// <param name="LeaseUntil">Until then no other process claims; after it, the claim is abandoned and the next one takes over.</param>
public sealed record LeaseClaim(LeaseStatus Status, Guid? ClaimId = null, DateTimeOffset? WindowFrom = null,
    DateTimeOffset? WindowTo = null, DateTimeOffset? LeaseUntil = null)
{
    /// <summary>Whether this caller holds the lease.</summary>
    public bool Won => Status == LeaseStatus.Claimed;
}

/// <summary>What a claim asks for.</summary>
public sealed record LeaseOptions
{
    /// <summary>
    /// How long no other process may claim: longer than a tick takes. A process that dies mid-tick holds the worker off
    /// for at most this long. Default 5 minutes.
    /// </summary>
    public TimeSpan Lease { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// How long after the last claim (by any process) a window is handed out again; a timer passes a little under its
    /// interval, so processes ticking at different offsets still run once per interval between them. Zero (the default):
    /// any later moment, as a "run now" call wants.
    /// </summary>
    public TimeSpan MinAge { get; init; } = TimeSpan.Zero;

    /// <summary>
    /// How far behind the database's <c>now()</c> the window's end may be held, at most, while a transaction older than
    /// it is open. A row's timestamp is its writer's transaction start, so a row dated inside a window can commit after
    /// the window was read: the window ends before the oldest open transaction, and at least a second before now. A
    /// transaction whose start can't be seen (any session of another role, even idle, unless the app's role has
    /// pg_read_all_stats; untracked; prepared) holds it the whole way. Default 10
    /// minutes. <see cref="TimeSpan.Zero"/>: the window ends at now and open transactions aren't waited for, for a worker
    /// that needs only the lease (its tick reads state, not "what is new since"). Otherwise at least one second.
    /// </summary>
    public TimeSpan MaxHold { get; init; } = TimeSpan.FromMinutes(10);
}

/// <summary>
/// Worker-cursor leases: one process at a time runs a scheduled job's tick, across replicas and through a deploy's
/// overlap, and a "new since" poller's mark moves only when its tick finishes. One row per worker key in
/// <c>worker_cursor</c> (<see cref="PostgresSchema"/>), or a table of the same shape the host names.
/// <para>
/// A claim takes a per-key try-lock (a second claimer skips at once, it never waits behind the first) and leases the
/// window to a fresh claim id. Finish moves the mark to the window's end; release leaves it and resets the minimum-age
/// clock, so the window is claimed again at once. A claim nobody finishes or releases (its process died) is taken over
/// after its lease. Finish and release name the claim id, so a claim that lost its lease can neither move the mark nor
/// drop the new holder's lease: they answer false. All times are database time: one clock whichever process claims.
/// </para>
/// </summary>
public sealed class WorkerLeases
{
    private readonly NpgsqlDataSource _dataSource;
    private readonly string _table;
    private readonly string _tableName;

    /// <param name="dataSource">The database.</param>
    /// <param name="table">The cursor table, plain or schema-qualified; <c>worker_cursor</c> by default.</param>
    public WorkerLeases(NpgsqlDataSource dataSource, string table = "worker_cursor")
    {
        ArgumentNullException.ThrowIfNull(dataSource);
        _dataSource = dataSource;
        _table = Identifier.QuoteTable(table);
        _tableName = table;
    }

    /// <summary>
    /// Claims <paramref name="workerKey"/>'s next window. The first claim anywhere creates the row at now and wins an
    /// empty window, so a first boot runs its tick and a poller reads nothing old. Expected outcomes are answered, never
    /// thrown; a database failure throws as it would anywhere.
    /// </summary>
    public async Task<LeaseClaim> ClaimAsync(string workerKey, LeaseOptions? options = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workerKey);
        options ??= new LeaseOptions();
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.Lease, TimeSpan.Zero, nameof(options));
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MinAge, TimeSpan.Zero, nameof(options));
        if (options.MaxHold != TimeSpan.Zero && options.MaxHold < SettleFloor)
            throw new ArgumentOutOfRangeException(nameof(options), options.MaxHold, "MaxHold is zero or at least one second.");

        await using var conn = await _dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

        // Taken first: every claim's write happens under it, so no claimer waits on another claimer's uncommitted row.
        // The second key is a constant, as Echo of Dreams' fn_claim_worker_cursor_window takes it, so the two skip each
        // other during a deploy that runs both; one worker key means one worker, whatever the table.
        await using (var lockCmd = new NpgsqlCommand("SELECT pg_try_advisory_xact_lock(hashtext(@key), hashtext('worker_cursor'))", conn, tx))
        {
            lockCmd.Parameters.AddWithValue("key", workerKey);
            if (!(bool)(await lockCmd.ExecuteScalarAsync(ct).ConfigureAwait(false))!) return new LeaseClaim(LeaseStatus.Held);
        }

        // First claim anywhere: the row starts at now with an empty window, already leased to this claim.
        var claim = Guid.CreateVersion7();
        await using (var first = new NpgsqlCommand($"""
            INSERT INTO {_table} (worker_key, cursor_at, claim_id, claimed_to, lease_until, last_claimed_at, updated_at)
            VALUES (@key, now(), @claim, now(), now() + @lease, now(), now())
            ON CONFLICT (worker_key) DO NOTHING
            RETURNING cursor_at, lease_until
            """, conn, tx))
        {
            first.Parameters.AddWithValue("key", workerKey);
            first.Parameters.AddWithValue("claim", claim);
            first.Parameters.AddWithValue("lease", options.Lease);
            await using var reader = await first.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var at = reader.GetFieldValue<DateTimeOffset>(0);
                var until = reader.GetFieldValue<DateTimeOffset>(1);
                await reader.DisposeAsync().ConfigureAwait(false);
                await tx.CommitAsync(ct).ConfigureAwait(false);
                return new LeaseClaim(LeaseStatus.Claimed, claim, at, at, until);
            }
        }

        // FOR UPDATE: a finish or release is one statement outside the try-lock; reading the row locked means this claim
        // sees its result. The window's end is computed in the same statement, from the same now().
        DateTimeOffset cursorAt, to;
        bool live, notDue;
        await using (var read = new NpgsqlCommand($"""
            WITH open_tx AS (
                SELECT min(a.xact_start) FILTER (WHERE a.xact_start IS NOT NULL AND a.backend_start IS NOT NULL) AS oldest,
                       coalesce(bool_or(
                           (a.backend_start IS NULL AND a.usesysid IS NOT NULL)                -- another role's session
                           OR (a.backend_start IS NOT NULL AND a.xact_start IS NULL
                               AND a.state IN ('disabled', 'idle in transaction'))), false)     -- untracked, unreported
                       OR EXISTS (SELECT 1 FROM pg_prepared_xacts p WHERE p.database = current_database()) AS undated
                  FROM pg_stat_activity a
                 WHERE a.datname = current_database()
                   AND a.pid <> pg_backend_pid()
                   AND (a.backend_type IS NULL OR a.backend_type NOT IN ('autovacuum worker', 'autovacuum launcher', 'walsender'))
            )
            SELECT c.cursor_at,
                   c.claim_id IS NOT NULL AND c.lease_until > now(),
                   @minAge > interval '0' AND c.last_claimed_at IS NOT NULL AND c.last_claimed_at + @minAge > now(),
                   CASE WHEN @maxHold = interval '0' THEN now()
                        WHEN o.undated THEN now() - @maxHold
                        ELSE greatest(least(now() - interval '1 second', coalesce(o.oldest - interval '1 microsecond', 'infinity')),
                                      now() - @maxHold) END
              FROM {_table} c CROSS JOIN open_tx o
             WHERE c.worker_key = @key
               FOR UPDATE OF c
            """, conn, tx))
        {
            read.Parameters.AddWithValue("key", workerKey);
            read.Parameters.AddWithValue("minAge", options.MinAge);
            read.Parameters.AddWithValue("maxHold", options.MaxHold);
            await using var reader = await read.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (!await reader.ReadAsync(ct).ConfigureAwait(false)) throw new InvalidOperationException($"{_tableName}: the row for {workerKey} vanished mid-claim.");
            cursorAt = reader.GetFieldValue<DateTimeOffset>(0);
            live = reader.GetBoolean(1);
            notDue = reader.GetBoolean(2);
            to = reader.GetFieldValue<DateTimeOffset>(3);
        }

        if (live) return new LeaseClaim(LeaseStatus.Held);
        if (notDue) return new LeaseClaim(LeaseStatus.NotDue);
        // Monotonic: a window never ends before it starts.
        if (to <= cursorAt) return new LeaseClaim(LeaseStatus.NothingNew);

        DateTimeOffset leaseUntil;
        await using (var take = new NpgsqlCommand($"""
            UPDATE {_table}
               SET claim_id = @claim, claimed_to = @to, lease_until = now() + @lease, last_claimed_at = now(), updated_at = now()
             WHERE worker_key = @key
            RETURNING lease_until
            """, conn, tx))
        {
            take.Parameters.AddWithValue("key", workerKey);
            take.Parameters.AddWithValue("claim", claim);
            take.Parameters.AddWithValue("to", to);
            take.Parameters.AddWithValue("lease", options.Lease);
            await using var reader = await take.ExecuteReaderAsync(ct).ConfigureAwait(false);
            await reader.ReadAsync(ct).ConfigureAwait(false);
            leaseUntil = reader.GetFieldValue<DateTimeOffset>(0);
        }
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return new LeaseClaim(LeaseStatus.Claimed, claim, cursorAt, to, leaseUntil);
    }

    /// <summary>
    /// The tick is done: the mark moves to the window's end and the lease goes. False (and no change) when
    /// <paramref name="claimId"/> no longer holds the window: it was released, or its lease ran out and another process
    /// claimed it, which then covers the window itself.
    /// </summary>
    public Task<bool> FinishAsync(string workerKey, Guid claimId, CancellationToken ct = default) =>
        EndAsync(workerKey, claimId, $"""
            UPDATE {_table}
               SET cursor_at = claimed_to, claim_id = NULL, claimed_to = NULL, lease_until = NULL, updated_at = now()
             WHERE worker_key = @key AND claim_id = @claim AND claimed_to IS NOT NULL
            """, ct);

    /// <summary>
    /// The tick did nothing it must not repeat (it failed before its first effect): the lease goes, the mark stays, and
    /// the minimum-age clock is reset, so the next claim covers the same window at once. False (and no change) when
    /// <paramref name="claimId"/> no longer holds the window.
    /// </summary>
    public Task<bool> ReleaseAsync(string workerKey, Guid claimId, CancellationToken ct = default) =>
        EndAsync(workerKey, claimId, $"""
            UPDATE {_table}
               SET claim_id = NULL, claimed_to = NULL, lease_until = NULL, last_claimed_at = NULL, updated_at = now()
             WHERE worker_key = @key AND claim_id = @claim
            """, ct);

    private async Task<bool> EndAsync(string workerKey, Guid claimId, string sql, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workerKey);
        await using var cmd = _dataSource.CreateCommand(sql);
        cmd.Parameters.AddWithValue("key", workerKey);
        cmd.Parameters.AddWithValue("claim", claimId);
        return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1;
    }

    private static readonly TimeSpan SettleFloor = TimeSpan.FromSeconds(1);
}
