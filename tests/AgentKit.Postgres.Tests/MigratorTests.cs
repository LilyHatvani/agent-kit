using Npgsql;

namespace AgentKit.Postgres.Tests;

/// <summary>Each script runs once, whoever races to run it; a script that fails leaves nothing of itself behind.</summary>
public sealed class MigratorTests : TestDatabase
{
    private static MigrationScript S(string name, string sql) => new(name, sql);

    private Task<long> Count(string sql) => Scalar<long>(sql);

    private async Task<string[]> Recorded()
    {
        await using var c = await OpenAsync();
        await using var cmd = new NpgsqlCommand("SELECT name FROM schema_migrations ORDER BY name", c);
        await using var reader = await cmd.ExecuteReaderAsync(Ct);
        var names = new List<string>();
        while (await reader.ReadAsync(Ct)) names.Add(reader.GetString(0));
        return [.. names];
    }

    private Task<bool> TableExists(string name) => Scalar<bool>($"SELECT to_regclass('{name}') IS NOT NULL");

    [Fact]
    public async Task Racing_processes_apply_each_script_exactly_once()
    {
        // 0002 is not idempotent: a second run would insert a second row.
        MigrationScript[] scripts =
        [
            S("0001_hits.sql", "CREATE TABLE hits (n int NOT NULL)"),
            S("0002_first_hit.sql", "INSERT INTO hits VALUES (1)"),
            S("0003_schema.sql", PostgresSchema.ReadScript()),
        ];
        var afterRuns = 0;
        var options = new MigratorOptions { AfterScripts = (_, _) => { Interlocked.Increment(ref afterRuns); return Task.CompletedTask; } };

        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => Migrator.RunAsync(Cs, scripts, options, Ct), Ct)));

        Assert.Equal(1L, await Count("SELECT count(*) FROM hits"));
        Assert.Equal(["0001_hits.sql", "0002_first_hit.sql", "0003_schema.sql"], await Recorded());
        Assert.Single(results, r => r.Applied.Count == 3);
        Assert.All(results.Where(r => r.Applied.Count == 0), r => Assert.Equal(3, r.AlreadyApplied));
        Assert.Equal(8, afterRuns); // every start, under the lock

        var again = await Migrator.RunAsync(Cs, scripts, options, Ct);
        Assert.Empty(again.Applied);
        Assert.Equal(1L, await Count("SELECT count(*) FROM hits"));
    }

    [Fact]
    public async Task A_failed_script_leaves_nothing_of_itself_and_the_scripts_after_it_never_run()
    {
        MigrationScript[] broken =
        [
            S("0001_a.sql", "CREATE TABLE a (id int)"),
            S("0002_b.sql", "CREATE TABLE b (id int); INSERT INTO a VALUES (1); SELECT 1 / 0"),
            S("0003_c.sql", "CREATE TABLE c (id int)"),
        ];

        var e = await Assert.ThrowsAsync<MigrationFailedException>(() => Migrator.RunAsync(Cs, broken, ct: Ct));
        Assert.Equal("0002_b.sql", e.Script);
        Assert.Equal("22012", Assert.IsType<PostgresException>(e.InnerException).SqlState);

        Assert.True(await TableExists("a"));
        Assert.False(await TableExists("b"));
        Assert.False(await TableExists("c"));
        Assert.Equal(0L, await Count("SELECT count(*) FROM a"));
        Assert.Equal(["0001_a.sql"], await Recorded());

        // Fixed, the next start (the lock was given back) applies the rest.
        MigrationScript[] fixedScripts = [broken[0], S("0002_b.sql", "CREATE TABLE b (id int); INSERT INTO a VALUES (1)"), broken[2]];
        var result = await Migrator.RunAsync(Cs, fixedScripts, ct: Ct);
        Assert.Equal(["0002_b.sql", "0003_c.sql"], result.Applied);
        Assert.Equal(1, result.AlreadyApplied);
        Assert.Equal(1L, await Count("SELECT count(*) FROM a"));
        Assert.True(await TableExists("c"));
    }

    [Fact]
    public async Task A_script_waiting_on_a_table_lock_gives_up_after_its_timeout_or_retries_until_the_lock_is_free()
    {
        await Migrator.RunAsync(Cs, [S("0001_a.sql", "CREATE TABLE a (id int)")], ct: Ct);
        MigrationScript[] scripts = [S("0001_a.sql", "CREATE TABLE a (id int)"), S("0002_alter.sql", "ALTER TABLE a ADD COLUMN note text")];

        // A long transaction holds the table.
        await using var holder = await OpenAsync();
        var tx = await holder.BeginTransactionAsync(Ct);
        await using (var cmd = new NpgsqlCommand("LOCK TABLE a IN ACCESS SHARE MODE", holder, tx)) await cmd.ExecuteNonQueryAsync(Ct);

        var e = await Assert.ThrowsAsync<MigrationFailedException>(() =>
            Migrator.RunAsync(Cs, scripts, new MigratorOptions { LockTimeout = TimeSpan.FromMilliseconds(100) }, Ct));
        Assert.Equal("55P03", Assert.IsType<PostgresException>(e.InnerException).SqlState);
        Assert.Equal(["0001_a.sql"], await Recorded());

        var retrying = Migrator.RunAsync(Cs, scripts,
            new MigratorOptions { LockTimeout = TimeSpan.FromMilliseconds(100), LockRetryFor = TimeSpan.FromSeconds(30) }, Ct);
        await Task.Delay(700, Ct);
        Assert.False(retrying.IsCompleted);
        await tx.RollbackAsync(Ct);
        await tx.DisposeAsync();

        Assert.Equal(["0002_alter.sql"], (await retrying).Applied);
        Assert.True(await Scalar<bool>("SELECT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_name = 'a' AND column_name = 'note')"));
    }

    [Fact]
    public async Task A_script_longer_than_the_connection_strings_command_timeout_still_completes()
    {
        var shortTimeout = new NpgsqlConnectionStringBuilder(Cs) { CommandTimeout = 1 }.ConnectionString;
        var result = await Migrator.RunAsync(shortTimeout, [S("0001_slow.sql", "SELECT pg_sleep(2); CREATE TABLE slow (id int)")], ct: Ct);
        Assert.Equal(["0001_slow.sql"], result.Applied);
        Assert.True(await TableExists("slow"));
    }

    [Fact]
    public async Task A_failing_after_scripts_step_gives_the_lock_back_for_the_next_start()
    {
        MigrationScript[] scripts = [S("0001_a.sql", "CREATE TABLE a (id int)")];
        await Assert.ThrowsAsync<InvalidOperationException>(() => Migrator.RunAsync(Cs, scripts,
            new MigratorOptions { AfterScripts = (_, _) => throw new InvalidOperationException("grant failed") }, Ct));

        var next = await Migrator.RunAsync(Cs, scripts, ct: Ct).WaitAsync(TimeSpan.FromSeconds(30), Ct);
        Assert.Equal(1, next.AlreadyApplied);
    }

    [Fact]
    public void Embedded_scripts_under_a_prefix_nothing_matches_are_refused_rather_than_read_as_none()
    {
        Assert.Throws<ArgumentException>(() => MigrationScript.FromEmbeddedResources(typeof(MigratorTests).Assembly, "migrations/"));
    }

    [Fact]
    public async Task Two_scripts_with_one_name_are_refused_before_anything_runs()
    {
        await Assert.ThrowsAsync<ArgumentException>(() =>
            Migrator.RunAsync(Cs, [S("0001.sql", "CREATE TABLE x (id int)"), S("0001.sql", "CREATE TABLE y (id int)")], ct: Ct));
        Assert.False(await TableExists("x"));
    }
}
