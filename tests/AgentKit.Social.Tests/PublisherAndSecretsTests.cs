using System.Net;

namespace AgentKit.Social.Tests;

public sealed class PublisherTests : IDisposable
{
    private readonly TestHost _host = new();

    public void Dispose() => _host.Dispose();

    private ISocialChannel X() => _host.Channels.X(new XAccount("x-user-access-token-0123456789"));

    private static SocialPost Post(string key = "post-1") => new() { Text = "Hello", IdempotencyKey = key };

    [Fact]
    public async Task A_posted_key_answers_with_the_earlier_post_and_sends_nothing()
    {
        _host.Network.Respond = _ => FakeNetwork.Json(HttpStatusCode.Created, new { data = new { id = "1" } });
        var first = await _host.Publisher.PostAsync(X(), Post());
        var again = await _host.Publisher.PostAsync(X(), Post());

        Assert.True(first.Posted);
        Assert.False(first.AlreadyPosted);
        Assert.True(again.AlreadyPosted);
        Assert.Equal(first.PostUrl, again.PostUrl);
        Assert.Single(_host.Network.Seen);
    }

    [Fact]
    public async Task A_refusal_that_created_nothing_lets_the_next_call_start_afresh()
    {
        _host.Network.Respond = _ => FakeNetwork.Json(HttpStatusCode.TooManyRequests, new { title = "Too Many Requests" });
        var limited = await _host.Publisher.PostAsync(X(), Post());
        Assert.Equal(SocialFailureKind.RateLimited, limited.Failure!.Kind);
        Assert.Equal(SocialAttemptState.Failed, _host.Ledger.Find("post-1")!.State);

        _host.Network.Respond = _ => FakeNetwork.Json(HttpStatusCode.Created, new { data = new { id = "2" } });
        var retried = await _host.Publisher.PostAsync(X(), Post());
        Assert.True(retried.Posted);
        Assert.Equal(2, _host.Network.Seen.Count);
    }

    [Fact]
    public async Task A_connection_that_never_opened_created_nothing_either()
    {
        _host.Network.Fail = _ => _host.Network.Seen.Count == 1 ? new HttpRequestException(HttpRequestError.ConnectionError, "refused") : null;
        var refused = await _host.Publisher.PostAsync(X(), Post());
        Assert.Equal(SocialFailureKind.Transient, refused.Failure!.Kind);
        Assert.False(refused.Failure.MayHavePosted);

        _host.Network.Respond = _ => FakeNetwork.Json(HttpStatusCode.Created, new { data = new { id = "3" } });
        Assert.True((await _host.Publisher.PostAsync(X(), Post())).Posted);
    }

    [Fact]
    public async Task A_post_that_doesnt_fit_is_refused_without_a_ledger_row()
    {
        var result = await _host.Publisher.PostAsync(X(), new SocialPost { Text = new string('a', 281), IdempotencyKey = "long" });
        Assert.Equal(SocialFailureKind.Rejected, result.Failure!.Kind);
        Assert.Null(_host.Ledger.Find("long"));
        Assert.Empty(_host.Network.Seen);
    }

    [Fact]
    public async Task A_post_to_the_ticked_channels_answers_per_channel_and_a_rerun_sends_only_what_isnt_up()
    {
        var mastodonUp = false;
        _host.Network.Respond = r => r.Uri.Host switch
        {
            "api.x.com" => FakeNetwork.Json(HttpStatusCode.Created, new { data = new { id = "1" } }),
            "discord.com" when r.Method == HttpMethod.Post => FakeNetwork.Json(HttpStatusCode.OK, new { id = "5", channel_id = "7" }),
            "discord.com" => FakeNetwork.Json(HttpStatusCode.OK, new { guild_id = "9" }),
            "m.example" when mastodonUp => FakeNetwork.Json(HttpStatusCode.OK, new { id = "3", url = "https://m.example/@w/3" }),
            _ => FakeNetwork.Json(HttpStatusCode.UnprocessableEntity, new { error = "Validation failed: try later" }),
        };
        SocialDelivery[] ticked =
        [
            new("ch-x", X(), Post("ignored") with { Text = "For X" }),
            new("ch-masto", _host.Channels.Mastodon(new MastodonAccount(new Uri("https://m.example"), "token-1")), Post("ignored") with { Text = "For Mastodon" }),
            new("ch-discord", _host.Channels.Discord(new DiscordWebhook(new Uri("https://discord.com/api/webhooks/1/abcdefghijklmnop"))), Post("ignored") with { Text = "For Discord" }),
        ];

        var first = await _host.Publisher.PostEachAsync("blog-post:42", ticked);
        Assert.Equal(["ch-x", "ch-masto", "ch-discord"], first.Select(r => r.ChannelKey));
        Assert.True(first[0].Result.Posted);
        Assert.Equal(SocialFailureKind.Rejected, first[1].Result.Failure!.Kind);
        Assert.True(first[2].Result.Posted);
        Assert.Equal(SocialAttemptState.Posted, _host.Ledger.Find("blog-post:42:channel:ch-x")!.State);
        Assert.Equal("For X", _host.Network.Seen.Single(s => s.Uri.Host == "api.x.com").Json.GetProperty("text").GetString());

        mastodonUp = true;
        var sent = _host.Network.Seen.Count;
        var rerun = await _host.Publisher.PostEachAsync("blog-post:42", ticked);
        Assert.True(rerun[0].Result.AlreadyPosted);
        Assert.True(rerun[1].Result.Posted);
        Assert.False(rerun[1].Result.AlreadyPosted);
        Assert.True(rerun[2].Result.AlreadyPosted);
        Assert.Equal(sent + 1, _host.Network.Seen.Count);
        Assert.Equal("m.example", _host.Network.Seen[^1].Uri.Host);

        await Assert.ThrowsAsync<ArgumentException>(() => _host.Publisher.PostEachAsync("blog-post:43", [ticked[0], ticked[0]]));
    }

    [Fact]
    public async Task A_call_cancelled_before_sending_leaves_no_pending_attempt()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _host.Publisher.PostAsync(X(), Post(), cancellationToken: cts.Token));
        Assert.Null(_host.Ledger.Find("post-1"));

        _host.Network.Respond = _ => FakeNetwork.Json(HttpStatusCode.Created, new { data = new { id = "1" } });
        Assert.True((await _host.Publisher.PostAsync(X(), Post())).Posted);
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, "text/html")]
    [InlineData(true, "not a media type")]
    public async Task A_card_every_network_would_drop_or_choke_on_is_refused_before_anything_is_sent(bool withLink, string? imageType)
    {
        var post = new SocialPost
        {
            Text = "Hello",
            Link = withLink ? new Uri("https://blog.example.com/p") : null,
            Card = new LinkCard { Title = "T", Image = Pictures.Png(16), ImageContentType = imageType },
            IdempotencyKey = "card",
        };
        ISocialChannel[] channels =
        [
            _host.Channels.Bluesky(new BlueskyAccount("a.bsky.social", "pass-word")),
            _host.Channels.Mastodon(new MastodonAccount(new Uri("https://m.example"), "token-1")),
            _host.Channels.Discord(new DiscordWebhook(new Uri("https://discord.com/api/webhooks/1/abcdefghijklmnop"))),
            X(),
        ];
        foreach (var channel in channels)
        {
            var result = await _host.Publisher.PostAsync(channel, post);
            Assert.Equal(SocialFailureKind.Rejected, result.Failure!.Kind);
        }
        Assert.Empty(_host.Network.Seen);
        Assert.Null(_host.Ledger.Find("card"));
    }

    [Fact]
    public async Task A_key_used_for_another_channel_is_a_programming_error()
    {
        _host.Network.Respond = _ => FakeNetwork.Json(HttpStatusCode.Created, new { data = new { id = "1" } });
        await _host.Publisher.PostAsync(X(), Post());
        var discord = _host.Channels.Discord(new DiscordWebhook(new Uri("https://discord.com/api/webhooks/1/abcdefghijklmnop")));
        await Assert.ThrowsAsync<SocialChannelMismatchException>(() => _host.Publisher.PostAsync(discord, Post()));
    }

    private const string HookToken = "abcdefghijklmnop";

    private ISocialChannel Hook(string id, string? thread = null) =>
        _host.Channels.Discord(new DiscordWebhook(new Uri($"https://discord.com/api/webhooks/{id}/{HookToken}" + (thread is null ? "" : "?thread_id=" + thread))));

    private void AnswerXAndDiscord() => _host.Network.Respond = r => r.Uri.Host switch
    {
        "api.x.com" => FakeNetwork.Json(HttpStatusCode.Created, new { data = new { id = "1" } }),
        "discord.com" when r.Method == HttpMethod.Post => FakeNetwork.Json(HttpStatusCode.OK, new { id = "5", channel_id = "7", guild_id = "9" }),
        _ => FakeNetwork.Json(HttpStatusCode.OK, new { guild_id = "9" }),
    };

    [Fact]
    public async Task A_channel_whose_account_changed_is_that_deliverys_refusal_and_the_others_still_answer()
    {
        AnswerXAndDiscord();
        await _host.Publisher.PostEachAsync("blog-post:50", [new("ch-x", X(), Post()), new("ch-discord", Hook("1"), Post())]);
        var sent = _host.Network.Seen.Count;

        // The webhook was deleted and made again: same channel row, a new webhook id.
        var rerun = await _host.Publisher.PostEachAsync("blog-post:50", [new("ch-x", X(), Post()), new("ch-discord", Hook("2"), Post())]);

        Assert.True(rerun[0].Result.AlreadyPosted);
        Assert.Equal(SocialFailureKind.Rejected, rerun[1].Result.Failure!.Kind);
        Assert.Equal(SocialFailureCodes.ChannelMismatch, rerun[1].Result.Failure!.Code);
        Assert.False(rerun[1].Result.Failure!.MayHavePosted);
        Assert.Equal(sent, _host.Network.Seen.Count);
        // PostAsync on its own still throws: one call, one channel, the caller's mistake to see.
        await Assert.ThrowsAsync<SocialChannelMismatchException>(() =>
            _host.Publisher.PostAsync(Hook("2"), Post(SocialPublisher.KeyFor("blog-post:50", "ch-discord"))));
    }

    [Fact]
    public async Task A_refused_mismatch_leaves_the_posted_row_as_it_was_and_the_old_account_still_reads_it_as_up()
    {
        AnswerXAndDiscord();
        var key = SocialPublisher.KeyFor("blog-post:53", "ch-discord");
        await _host.Publisher.PostEachAsync("blog-post:53", [new("ch-discord", Hook("1"), Post())]);
        var row = _host.Ledger.Find(key);
        var sent = _host.Network.Seen.Count;

        var refused = await _host.Publisher.PostEachAsync("blog-post:53", [new("ch-discord", Hook("2"), Post())]);
        var back = await _host.Publisher.PostEachAsync("blog-post:53", [new("ch-discord", Hook("1"), Post())]);

        Assert.Equal(SocialFailureCodes.ChannelMismatch, refused[0].Result.Failure!.Code);
        Assert.True(back[0].Result.AlreadyPosted);
        Assert.Equal(sent, _host.Network.Seen.Count);
        Assert.Equal(row, _host.Ledger.Find(key));
    }

    [Fact]
    public async Task A_post_that_doesnt_fit_is_rejected_with_no_code_so_it_is_never_read_as_a_mismatch()
    {
        var results = await _host.Publisher.PostEachAsync("blog-post:56", [new("ch-x", X(), Post() with { Text = new string('a', 281) })]);

        Assert.Equal(SocialFailureKind.Rejected, results[0].Result.Failure!.Kind);
        Assert.Null(results[0].Result.Failure!.Code);
        Assert.Empty(_host.Network.Seen);
    }

    [Fact]
    public async Task A_pending_row_under_another_account_stays_pending_with_its_token()
    {
        AnswerXAndDiscord();
        var key = SocialPublisher.KeyFor("blog-post:54", "ch-discord");
        var pending = new SocialAttemptRecord
        {
            IdempotencyKey = key,
            ChannelId = "discord-webhook:1",
            Token = "earlier-try",
            StartedAt = DateTimeOffset.UtcNow.AddMinutes(-5),
            State = SocialAttemptState.Pending,
        };
        await _host.Ledger.BeginAsync(pending, CancellationToken.None);

        var refused = await _host.Publisher.PostEachAsync("blog-post:54", [new("ch-discord", Hook("2"), Post())]);

        Assert.Equal(SocialFailureCodes.ChannelMismatch, refused[0].Result.Failure!.Code);
        Assert.Equal(pending, _host.Ledger.Find(key));
        Assert.Empty(_host.Network.Seen);
    }

    [Fact]
    public async Task A_failed_row_under_the_old_account_is_no_claim_so_the_new_account_posts_and_owns_the_key()
    {
        AnswerXAndDiscord();
        var key = SocialPublisher.KeyFor("blog-post:55", "ch-discord");
        await _host.Ledger.BeginAsync(new SocialAttemptRecord
        {
            IdempotencyKey = key,
            ChannelId = "discord-webhook:1",
            Token = "failed-try",
            StartedAt = DateTimeOffset.UtcNow.AddMinutes(-5),
            State = SocialAttemptState.Failed,
        }, CancellationToken.None);

        var result = await _host.Publisher.PostEachAsync("blog-post:55", [new("ch-discord", Hook("2"), Post())]);

        Assert.True(result[0].Result.Posted, result[0].Result.Failure?.Message);
        Assert.Equal("discord-webhook:2", _host.Ledger.Find(key)!.ChannelId);
        Assert.Equal(SocialAttemptState.Posted, _host.Ledger.Find(key)!.State);
    }

    [Fact]
    public async Task One_webhook_in_two_threads_through_two_channel_rows_posts_twice_once_into_each_thread()
    {
        AnswerXAndDiscord();
        var results = await _host.Publisher.PostEachAsync("blog-post:51",
            [new("ch-thread-a", Hook("1", "111"), Post()), new("ch-thread-b", Hook("1", "222"), Post())]);

        Assert.All(results, r => Assert.True(r.Result.Posted, r.Result.Failure?.Message));
        var posts = _host.Network.Seen.Where(s => s.Method == HttpMethod.Post).Select(s => s.Uri.Query).OrderBy(q => q, StringComparer.Ordinal).ToArray();
        Assert.Equal(["?wait=true&thread_id=111", "?wait=true&thread_id=222"], posts);
        Assert.Equal(SocialAttemptState.Posted, _host.Ledger.Find(SocialPublisher.KeyFor("blog-post:51", "ch-thread-a"))!.State);
        Assert.Equal(SocialAttemptState.Posted, _host.Ledger.Find(SocialPublisher.KeyFor("blog-post:51", "ch-thread-b"))!.State);
    }

    [Fact]
    public async Task A_pending_row_written_before_the_thread_was_sent_still_matches_its_threaded_webhook()
    {
        AnswerXAndDiscord();
        var key = SocialPublisher.KeyFor("blog-post:52", "ch-discord");
        // A row the published version wrote for the same ?thread_id URL: the id it had then, the answer lost.
        await _host.Ledger.BeginAsync(new SocialAttemptRecord
        {
            IdempotencyKey = key,
            ChannelId = "discord-webhook:1",
            Token = "earlier-try",
            StartedAt = DateTimeOffset.UtcNow.AddMinutes(-30),
            State = SocialAttemptState.Pending,
        }, CancellationToken.None);

        var rerun = await _host.Publisher.PostEachAsync("blog-post:52", [new("ch-discord", Hook("1", "888"), Post())]);

        Assert.Equal(SocialFailureKind.Unconfirmed, rerun[0].Result.Failure!.Kind);
        Assert.Empty(_host.Network.Seen);
    }

    [Fact]
    public async Task The_callers_cancellation_throws_and_an_expected_failure_never_does()
    {
        _host.Network.Fail = _ => new HttpRequestException("boom");
        var failed = await X().PostAsync(Post());
        Assert.False(failed.Posted);

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        _host.Network.Fail = null;
        _host.Network.Respond = _ => FakeNetwork.Json(HttpStatusCode.Created, new { data = new { id = "1" } });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => X().PostAsync(Post(), cts.Token));
    }

    [Fact]
    public void Every_channel_names_what_its_retry_can_check()
    {
        Assert.Equal(SocialIdempotencyKind.ReRead, _host.Channels.Bluesky(new BlueskyAccount("a.bsky.social", "pass-word")).Idempotency.Kind);
        Assert.Equal(TimeSpan.FromMinutes(50), _host.Channels.Mastodon(new MastodonAccount(new Uri("https://m.example"), "token-1")).Idempotency.Window);
        Assert.Equal(SocialIdempotencyKind.KeyWindow, _host.Channels.Discord(new DiscordBotChannel("token-1", "1")).Idempotency.Kind);
        Assert.Equal(SocialIdempotencyKind.None, _host.Channels.Discord(new DiscordWebhook(new Uri("https://discord.com/api/webhooks/1/abcdefghijklmnop"))).Idempotency.Kind);
        Assert.Equal(SocialIdempotencyKind.None, X().Idempotency.Kind);
    }
}

/// <summary>Credentials never reach a log line, a result, an exception or a ToString.</summary>
public sealed class SecretsTests : IDisposable
{
    private const string AppPassword = "bsky-app-pass-SECRET1";
    private const string MastodonToken = "mastodon-SECRET2-token";
    private const string WebhookToken = "webhook-SECRET3-token-abcdef";
    private const string BotToken = "bot-SECRET4-token";
    private const string XToken = "x-SECRET5-token";
    private static readonly string[] All = [AppPassword, MastodonToken, WebhookToken, BotToken, XToken, "x-keysecret-SECRET8", "x-tokensecret-SECRETA", "SECRET"];
    private readonly TestHost _host = new();

    public void Dispose() => _host.Dispose();

    private IEnumerable<ISocialChannel> Channels() =>
    [
        _host.Channels.Bluesky(new BlueskyAccount("writer.bsky.social", AppPassword)),
        _host.Channels.Mastodon(new MastodonAccount(new Uri("https://mastodon.example"), MastodonToken)),
        _host.Channels.Discord(new DiscordWebhook(new Uri($"https://discord.com/api/webhooks/42/{WebhookToken}"))),
        _host.Channels.Discord(new DiscordBotChannel(BotToken, "777")),
        _host.Channels.X(new XAccount(XToken)),
        _host.Channels.X(new XAccount("x-key-SECRET7", "x-keysecret-SECRET8", "x-token-SECRET9", "x-tokensecret-SECRETA")),
    ];

    private static SocialPost Post() => new() { Text = "Hello", Link = new Uri("https://blog.example.com/p"), IdempotencyKey = "k" };

    [Fact]
    public async Task A_network_that_echoes_the_credential_gets_it_scrubbed_from_results_and_logs()
    {
        // The worst case: every network answers with an error that repeats the request, credential included.
        _host.Network.Respond = r => FakeNetwork.Json(HttpStatusCode.BadRequest, new
        {
            error = $"bad request to {r.Uri} with {r.Header("Authorization")} and {r.Text}",
            message = $"bad request to {r.Uri} with {r.Header("Authorization")} and {r.Text}",
            detail = $"bad request to {r.Uri} with {r.Header("Authorization")} and {r.Text}",
        });
        var results = new List<SocialPostResult>();
        foreach (var channel in Channels())
            results.Add(await channel.PostAsync(Post()));

        Assert.All(results, r => Assert.False(r.Posted));
        Assert.NotEmpty(_host.Logs.Lines);   // the control: the failures were logged
        Assert.Contains(_host.Logs.Lines, l => l.Contains("refused", StringComparison.Ordinal));
        foreach (var secret in All)
        {
            Assert.All(results, r => Assert.DoesNotContain(secret, r.Failure!.Message, StringComparison.Ordinal));
            Assert.All(_host.Logs.Lines, l => Assert.DoesNotContain(secret, l, StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task Transport_failures_carry_no_credential_either()
    {
        _host.Network.Fail = r => new HttpRequestException($"failed {r.Uri}");
        foreach (var channel in Channels())
        {
            var result = await channel.PostAsync(Post());
            Assert.Equal(SocialFailureKind.Transient, result.Failure!.Kind);
            foreach (var secret in All) Assert.DoesNotContain(secret, result.Failure.Message, StringComparison.Ordinal);
        }
        Assert.NotEmpty(_host.Logs.Lines);
        foreach (var secret in All) Assert.All(_host.Logs.Lines, l => Assert.DoesNotContain(secret, l, StringComparison.Ordinal));
    }

    [Fact]
    public void Account_types_print_without_their_secrets()
    {
        object[] accounts =
        [
            new BlueskyAccount("writer.bsky.social", AppPassword),
            new MastodonAccount(new Uri("https://mastodon.example"), MastodonToken),
            new DiscordWebhook(new Uri($"https://discord.com/api/webhooks/42/{WebhookToken}")),
            new DiscordBotChannel(BotToken, "777"),
            new XAccount(XToken),
            new XClient("client", "client-SECRET6"),
        ];
        foreach (var account in accounts)
            Assert.DoesNotContain("SECRET", account.ToString(), StringComparison.Ordinal);
        foreach (var channel in Channels())
            Assert.DoesNotContain("SECRET", channel.Id, StringComparison.Ordinal);
    }
}
