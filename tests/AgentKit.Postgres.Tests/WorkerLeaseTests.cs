using Npgsql;

namespace AgentKit.Postgres.Tests;

/// <summary>One process holds a worker's lease at a time; an abandoned lease runs out and is taken over; the mark moves only on finish.</summary>
public sealed class WorkerLeaseTests : TestDatabase
{
    private WorkerLeases Leases = null!;
    private static readonly LeaseOptions LeaseOnly = new() { MaxHold = TimeSpan.Zero };

    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        await Exec(PostgresSchema.ReadScript());
        Leases = new WorkerLeases(Source);
    }

    private Task<DateTimeOffset> CursorAt(string key) =>
        Scalar<DateTime>($"SELECT cursor_at FROM worker_cursor WHERE worker_key = '{key}'").ContinueWith(t => new DateTimeOffset(t.Result, TimeSpan.Zero), TaskScheduler.Default);

    [Fact]
    public async Task The_first_claim_runs_with_an_empty_window_and_holds_off_everyone_until_it_finishes()
    {
        var first = await Leases.ClaimAsync("rules", LeaseOnly, Ct);
        Assert.Equal(LeaseStatus.Claimed, first.Status);
        Assert.Equal(first.WindowFrom, first.WindowTo);

        Assert.Equal(LeaseStatus.Held, (await Leases.ClaimAsync("rules", LeaseOnly, Ct)).Status);
        Assert.Equal(LeaseStatus.Claimed, (await Leases.ClaimAsync("link_check", LeaseOnly, Ct)).Status); // another worker is its own

        Assert.True(await Leases.FinishAsync("rules", first.ClaimId!.Value, Ct));
        Assert.False(await Leases.FinishAsync("rules", first.ClaimId!.Value, Ct)); // spent

        var next = await Leases.ClaimAsync("rules", LeaseOnly, Ct);
        Assert.Equal(LeaseStatus.Claimed, next.Status);
        Assert.Equal(first.WindowTo, next.WindowFrom);
        Assert.True(next.WindowTo > next.WindowFrom);
        Assert.True(await Leases.FinishAsync("rules", next.ClaimId!.Value, Ct));
        Assert.Equal(next.WindowTo, await CursorAt("rules"));
    }

    [Fact]
    public async Task Of_many_processes_claiming_at_once_exactly_one_wins()
    {
        await Leases.FinishAsync("rules", (await Leases.ClaimAsync("rules", LeaseOnly, Ct)).ClaimId!.Value, Ct);

        var claims = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => Task.Run(() => Leases.ClaimAsync("rules", LeaseOnly, Ct), Ct)));

        Assert.Single(claims, c => c.Won);
        Assert.All(claims.Where(c => !c.Won), c => Assert.Equal(LeaseStatus.Held, c.Status));
    }

    [Fact]
    public async Task An_abandoned_lease_runs_out_and_the_next_claim_takes_over_the_same_window()
    {
        var shortLease = LeaseOnly with { Lease = TimeSpan.FromSeconds(2) };
        await Leases.FinishAsync("rules", (await Leases.ClaimAsync("rules", shortLease, Ct)).ClaimId!.Value, Ct);
        var mark = await CursorAt("rules");

        // A process claims and dies without finishing.
        var dead = await Leases.ClaimAsync("rules", shortLease, Ct);
        Assert.True(dead.Won);
        Assert.Equal(LeaseStatus.Held, (await Leases.ClaimAsync("rules", shortLease, Ct)).Status);

        await Task.Delay(TimeSpan.FromMilliseconds(2300), Ct);
        var takeover = await Leases.ClaimAsync("rules", LeaseOnly, Ct); // a full lease: the asserts below run inside it
        Assert.Equal(LeaseStatus.Claimed, takeover.Status);
        Assert.Equal(mark, takeover.WindowFrom);             // the dead claim's window was never spent

        // The dead claim, come back to life, can neither move the mark nor drop the new holder's lease.
        Assert.False(await Leases.FinishAsync("rules", dead.ClaimId!.Value, Ct));
        Assert.False(await Leases.ReleaseAsync("rules", dead.ClaimId!.Value, Ct));
        Assert.Equal(mark, await CursorAt("rules"));
        Assert.Equal(LeaseStatus.Held, (await Leases.ClaimAsync("rules", LeaseOnly, Ct)).Status);

        Assert.True(await Leases.FinishAsync("rules", takeover.ClaimId!.Value, Ct));
        Assert.Equal(takeover.WindowTo, await CursorAt("rules"));
    }

    [Fact]
    public async Task A_release_keeps_the_mark_and_lets_the_window_be_claimed_again_at_once()
    {
        var hourly = LeaseOnly with { MinAge = TimeSpan.FromHours(1) };
        await Leases.FinishAsync("digest", (await Leases.ClaimAsync("digest", hourly, Ct)).ClaimId!.Value, Ct);
        var mark = await CursorAt("digest");
        Assert.Equal(LeaseStatus.NotDue, (await Leases.ClaimAsync("digest", hourly, Ct)).Status);

        // Run now (no minimum age), fail, give it back: the mark stays and the hourly timer may run it at once.
        var failed = await Leases.ClaimAsync("digest", LeaseOnly, Ct);
        Assert.True(await Leases.ReleaseAsync("digest", failed.ClaimId!.Value, Ct));
        Assert.Equal(mark, await CursorAt("digest"));
        var retry = await Leases.ClaimAsync("digest", hourly, Ct);
        Assert.Equal(LeaseStatus.Claimed, retry.Status);
        Assert.Equal(mark, retry.WindowFrom);
    }

    [Fact]
    public async Task A_transaction_open_since_before_the_mark_holds_every_window_back_until_it_ends()
    {
        await Leases.FinishAsync("rules", (await Leases.ClaimAsync("rules", LeaseOnly, Ct)).ClaimId!.Value, Ct);

        // A writer opens a transaction before the poller's first boot: rows it writes are dated before the mark.
        await using var writer = await OpenAsync();
        await using var tx = await writer.BeginTransactionAsync(Ct);
        DateTime writerStart;
        await using (var cmd = new NpgsqlCommand("SELECT now()", writer, tx)) writerStart = (DateTime)(await cmd.ExecuteScalarAsync(Ct))!;

        await Task.Delay(50, Ct);
        await Leases.FinishAsync("poster", (await Leases.ClaimAsync("poster", ct: Ct)).ClaimId!.Value, Ct);
        await Task.Delay(TimeSpan.FromMilliseconds(1100), Ct);

        // Held: the window may not end after the open transaction's start, which is before the mark. Nothing to hand out.
        Assert.Equal(LeaseStatus.NothingNew, (await Leases.ClaimAsync("poster", ct: Ct)).Status);
        // A lease-only worker isn't held back: its window runs to now, past the open transaction's start.
        var rules = await Leases.ClaimAsync("rules", LeaseOnly, Ct);
        Assert.Equal(LeaseStatus.Claimed, rules.Status);
        Assert.True(rules.WindowTo!.Value > new DateTimeOffset(writerStart, TimeSpan.Zero));

        await tx.CommitAsync(Ct);
        await Task.Delay(TimeSpan.FromMilliseconds(1100), Ct);
        var claim = await Leases.ClaimAsync("poster", ct: Ct);
        Assert.Equal(LeaseStatus.Claimed, claim.Status);
        Assert.True(claim.WindowTo > claim.WindowFrom);
        Assert.True(claim.WindowTo!.Value > new DateTimeOffset(writerStart, TimeSpan.Zero));
    }

    [Fact]
    public async Task A_row_committed_late_is_read_by_the_next_window_never_skipped()
    {
        await Exec("CREATE TABLE item (id int PRIMARY KEY, at timestamptz NOT NULL DEFAULT now())");
        await Leases.FinishAsync("poster", (await Leases.ClaimAsync("poster", ct: Ct)).ClaimId!.Value, Ct);
        await Task.Delay(TimeSpan.FromMilliseconds(1100), Ct);

        // A writer dates its row by its transaction's start, then takes its time to commit.
        await using var writer = await OpenAsync();
        await using var tx = await writer.BeginTransactionAsync(Ct);
        DateTime stamped;
        await using (var cmd = new NpgsqlCommand("INSERT INTO item (id) VALUES (1) RETURNING at", writer, tx))
            stamped = (DateTime)(await cmd.ExecuteScalarAsync(Ct))!;
        var at = new DateTimeOffset(stamped, TimeSpan.Zero);
        await Task.Delay(TimeSpan.FromMilliseconds(1100), Ct);

        // The window read now ends before the open transaction began, so the uncommitted row is not in it.
        var early = await Leases.ClaimAsync("poster", ct: Ct);
        Assert.Equal(LeaseStatus.Claimed, early.Status);
        Assert.True(early.WindowTo!.Value < at);
        Assert.True(await Leases.FinishAsync("poster", early.ClaimId!.Value, Ct));

        await tx.CommitAsync(Ct);
        await Task.Delay(TimeSpan.FromMilliseconds(1100), Ct);

        // The next window covers the row's timestamp: it is read once, by this window.
        var late = await Leases.ClaimAsync("poster", ct: Ct);
        Assert.Equal(LeaseStatus.Claimed, late.Status);
        Assert.True(late.WindowFrom!.Value < at && at <= late.WindowTo!.Value);
    }
}
