using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using Npgsql;

namespace AgentKit.Postgres;

/// <summary>One migration: its name (what the applied-scripts table records) and its SQL.</summary>
/// <param name="Name">The script's name, e.g. <c>0007_work_queue.sql</c>; unique, and never changed once applied.</param>
/// <param name="Sql">The script; it runs inside one transaction, so it holds no BEGIN or COMMIT of its own.</param>
public sealed record MigrationScript(string Name, string Sql)
{
    /// <summary>
    /// The scripts embedded in <paramref name="assembly"/> whose resource names start with <paramref name="prefix"/>, each
    /// named by the rest of its resource name, in ordinal order of that name (so zero-pad the numbers). Give the scripts
    /// a logical name in the project, e.g. <c>&lt;EmbeddedResource Include="Migrations\*.sql"
    /// LogicalName="migrations/%(Filename)%(Extension)" /&gt;</c>: by default .NET names them
    /// <c>RootNamespace.Folder.File.sql</c>. Throws when no resource matches, so a wrong prefix never reads as
    /// "nothing to apply".
    /// </summary>
    public static IReadOnlyList<MigrationScript> FromEmbeddedResources(Assembly assembly, string prefix)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        ArgumentNullException.ThrowIfNull(prefix);
        var scripts = new List<MigrationScript>();
        foreach (var resource in assembly.GetManifestResourceNames()
                     .Where(n => n.StartsWith(prefix, StringComparison.Ordinal))
                     .Order(StringComparer.Ordinal))
        {
            using var stream = assembly.GetManifestResourceStream(resource)!;
            using var reader = new StreamReader(stream);
            scripts.Add(new MigrationScript(resource[prefix.Length..], reader.ReadToEnd()));
        }
        if (scripts.Count == 0)
            throw new ArgumentException($"No embedded resource of {assembly.GetName().Name} starts with \"{prefix}\".", nameof(prefix));
        return scripts;
    }
}

/// <summary>How the migrator runs.</summary>
public sealed record MigratorOptions
{
    /// <summary>The key of the session-level advisory lock that keeps two processes from migrating at once.</summary>
    public const long DefaultLockKey = 0x4147_454E_544B_4D47; // "AGENTKMG"

    /// <summary>The applied-scripts table, plain or schema-qualified: <c>(name text PRIMARY KEY, applied_at timestamptz)</c>.</summary>
    public string Table { get; init; } = "schema_migrations";

    /// <summary>The advisory lock's key. A host that migrated under a key of its own keeps passing it.</summary>
    public long LockKey { get; init; } = DefaultLockKey;

    /// <summary>
    /// How long one attempt of a script waits for a table lock (<c>SET LOCAL lock_timeout</c>): a script queued behind a
    /// long transaction would otherwise block every query on its table while it waits. Null (the default) waits forever.
    /// The wait for the advisory lock, behind another process's migrations, is not bounded by it.
    /// </summary>
    public TimeSpan? LockTimeout { get; init; }

    /// <summary>
    /// How long a script whose attempt ran out of <see cref="LockTimeout"/> is tried again (each attempt rolls back whole,
    /// so a retry starts clean). Zero (the default): the first timeout fails the run.
    /// </summary>
    public TimeSpan LockRetryFor { get; init; } = TimeSpan.Zero;

    /// <summary>
    /// The longest any one command may run: the wait for the advisory lock, a script, <see cref="AfterScripts"/>'
    /// commands. Null (the default): no bound, whatever the connection string says, since a deploy behind another
    /// process's long migration, or a long backfill, must not fail part way. A host that wants its start to give up
    /// sets it.
    /// </summary>
    public TimeSpan? CommandTimeout { get; init; }

    /// <summary>
    /// Runs after the scripts on every start, on the migrator's connection while it still holds the lock: grants, a role
    /// the app connects as, seed rows. Null: nothing.
    /// </summary>
    public Func<NpgsqlConnection, CancellationToken, Task>? AfterScripts { get; init; }
}

/// <summary>What a run did.</summary>
/// <param name="Applied">The scripts this run applied, in order.</param>
/// <param name="AlreadyApplied">How many of the given scripts an earlier run had applied.</param>
public sealed record MigrationResult(IReadOnlyList<string> Applied, int AlreadyApplied);

/// <summary>
/// A script failed: it, and every script after it, is unapplied, and every script before it stays applied. The message
/// names the script; the inner exception is the database's.
/// </summary>
public sealed class MigrationFailedException : Exception
{
    /// <inheritdoc />
    public MigrationFailedException() { }

    /// <inheritdoc />
    public MigrationFailedException(string message) : base(message) { }

    /// <inheritdoc />
    public MigrationFailedException(string message, Exception inner) : base(message, inner) { }

    /// <summary>A failure of <paramref name="script"/>.</summary>
    public MigrationFailedException(string script, string message, Exception? inner) : base(message, inner) => Script = script;

    /// <summary>The script that failed.</summary>
    public string? Script { get; }
}

/// <summary>
/// The run-once migrator: each script once, in the order given, each in its own transaction together with the row that
/// records it, so a script is applied whole and recorded, or not at all. A session-level advisory lock keeps two
/// processes (replicas, a deploy's overlap) from migrating at once: the second waits, then finds the scripts applied.
/// </summary>
public static class Migrator
{
    private const string LockNotAvailable = "55P03";

    /// <summary>
    /// Applies the scripts not yet recorded in <see cref="MigratorOptions.Table"/> (created if missing), then runs
    /// <see cref="MigratorOptions.AfterScripts"/>. Needs a direct connection, never a transaction-pooling proxy: the
    /// lock is held by the session. The connection is its own (unpooled), so a cancelled or failed run never leaves the
    /// lock on a pooled session. Throws <see cref="MigrationFailedException"/> when a script fails.
    /// </summary>
    public static async Task<MigrationResult> RunAsync(string connectionString, IEnumerable<MigrationScript> scripts,
        MigratorOptions? options = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        ArgumentNullException.ThrowIfNull(scripts);
        options ??= new MigratorOptions();
        var list = scripts.ToList();
        var duplicate = list.GroupBy(s => s.Name, StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1);
        if (duplicate is not null) throw new ArgumentException($"Two scripts are named {duplicate.Key}.", nameof(scripts));
        if (list.Any(s => string.IsNullOrWhiteSpace(s.Name))) throw new ArgumentException("A script has no name.", nameof(scripts));
        if (options.LockTimeout is { } lt && lt < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(options), "LockTimeout is negative.");
        ArgumentOutOfRangeException.ThrowIfLessThan(options.LockRetryFor, TimeSpan.Zero, nameof(options));
        if (options.CommandTimeout is { } ctl && ctl <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(options), "CommandTimeout is null or positive.");

        var table = Identifier.QuoteTable(options.Table);
        // No command timeout by default: Npgsql's 30 s would end the wait for another process's migrations, and any
        // script longer than that, part way.
        var direct = new NpgsqlConnectionStringBuilder(connectionString)
        {
            Pooling = false,
            CommandTimeout = options.CommandTimeout is { } limit ? (int)Math.Ceiling(limit.TotalSeconds) : 0,
        }.ConnectionString;
        await using var conn = new NpgsqlConnection(direct);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await ExecAsync(conn, null, $"SELECT pg_advisory_lock({options.LockKey.ToString(CultureInfo.InvariantCulture)})", ct).ConfigureAwait(false);
        try
        {
            await ExecAsync(conn, null, $"""
                CREATE TABLE IF NOT EXISTS {table} (
                    name       text PRIMARY KEY,
                    applied_at timestamptz NOT NULL DEFAULT now())
                """, ct).ConfigureAwait(false);

            var applied = new HashSet<string>(StringComparer.Ordinal);
            await using (var cmd = new NpgsqlCommand($"SELECT name FROM {table}", conn))
            await using (var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false))
                while (await reader.ReadAsync(ct).ConfigureAwait(false)) applied.Add(reader.GetString(0));

            var ran = new List<string>();
            foreach (var script in list.Where(s => !applied.Contains(s.Name)))
            {
                await ApplyAsync(conn, table, script, options, ct).ConfigureAwait(false);
                ran.Add(script.Name);
            }

            if (options.AfterScripts is { } after) await after(conn, ct).ConfigureAwait(false);
            return new MigrationResult(ran, list.Count - ran.Count);
        }
        finally
        {
            // Never the caller's token: a cancelled start must still give the lock back. Closing the unpooled
            // connection would end the session (and the lock) anyway; this makes it explicit when the session lives on.
            if (conn.State == System.Data.ConnectionState.Open)
            {
                try { await ExecAsync(conn, null, $"SELECT pg_advisory_unlock({options.LockKey.ToString(CultureInfo.InvariantCulture)})", CancellationToken.None).ConfigureAwait(false); }
                catch (NpgsqlException) { /* the session ends with the connection, and the lock with it */ }
            }
        }
    }

    private static async Task ApplyAsync(NpgsqlConnection conn, string table, MigrationScript script, MigratorOptions options,
        CancellationToken ct)
    {
        var waitMs = options.LockTimeout is { } t && t > TimeSpan.Zero ? (long)Math.Ceiling(t.TotalMilliseconds) : 0;
        var clock = Stopwatch.StartNew();
        var pause = TimeSpan.FromMilliseconds(200);
        while (true)
        {
            try
            {
                await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
                await ExecAsync(conn, tx, $"SET LOCAL lock_timeout = {waitMs.ToString(CultureInfo.InvariantCulture)}", ct).ConfigureAwait(false);
                await ExecAsync(conn, tx, script.Sql, ct).ConfigureAwait(false);
                await using (var record = new NpgsqlCommand($"INSERT INTO {table} (name) VALUES (@name)", conn, tx))
                {
                    record.Parameters.AddWithValue("name", script.Name);
                    await record.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }
                await tx.CommitAsync(ct).ConfigureAwait(false);
                return;
            }
            catch (PostgresException e) when (e.SqlState == LockNotAvailable && clock.Elapsed + pause < options.LockRetryFor)
            {
                await Task.Delay(pause, ct).ConfigureAwait(false);
                pause = TimeSpan.FromTicks(Math.Min(pause.Ticks * 2, TimeSpan.FromSeconds(5).Ticks));
            }
            catch (PostgresException e)
            {
                throw new MigrationFailedException(script.Name, $"Migration {script.Name} failed ({e.SqlState}): {e.MessageText}", e);
            }
            catch (NpgsqlException e)
            {
                // A timeout or a lost connection: the script is applied and recorded whole or not at all (a lost answer to
                // the COMMIT itself may have committed it; the next start then finds it recorded).
                throw new MigrationFailedException(script.Name, $"Migration {script.Name} failed: {e.Message}", e);
            }
        }
    }

    private static async Task ExecAsync(NpgsqlConnection conn, NpgsqlTransaction? tx, string sql, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand(sql, conn, tx);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }
}
