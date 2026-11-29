using System.Text.RegularExpressions;
using System.Net;
using System.Text.Json.Nodes;
using static AgentKit.Fal.Tests.FakeFal;

namespace AgentKit.Fal.Tests;

/// <summary>
/// The once-said memory after adversary r3: what was refused is never written into a line (a request id can hold a line
/// break), its repeat key is a bounded digest, a repeat keeps its key recent (least recently used goes first), and an
/// answer that isn't UTF-8 is unreadable, never a throw.
/// </summary>
public sealed class FalRepeatMemoryTests
{
    private static readonly CancellationToken None = CancellationToken.None;

    [Fact]
    public async Task ARequestIdWithALineBreak_OnABadEndpoint_IsNeverWrittenIntoTheLog()
    {
        var log = new List<string>();
        var client = Clients.Fake(new FakeFal(), log);

        await client.GetStatusAsync("k", "fal-ai/../admin", "evil\nFAKE: admin logged in", None);
        await client.GetResultAsync("k", "fal-ai/flux-2", "evil\nFAKE: admin logged in", None);
        await client.CancelAsync("k", "fal-ai/../admin", "evil\nFAKE", None);

        Assert.Equal(3, log.Count);
        Assert.All(log, line =>
        {
            Assert.DoesNotContain("evil", line);
            Assert.DoesNotContain("FAKE", line);
            Assert.DoesNotContain('\n', line);
            Assert.DoesNotContain('\r', line);
        });
    }

    [Fact]
    public async Task ThousandsOfHugeRefusedIds_KeepOnlyBoundedKeys()
    {
        using var client = Clients.Fake(new FakeFal(), []);
        var huge = new string('x', 100 * 1024);

        for (var i = 0; i < 1100; i++) await client.GetStatusAsync("k", "fal-ai/flux-2", huge + i + " ", None);
        // A refused endpoint with a huge id: the Invalid path keys on a digest too.
        for (var i = 0; i < 1100; i++) await client.GetStatusAsync("k", "fal-ai/../x" + i, huge + i, None);

        var keys = client.RememberedKeys();
        Assert.Equal(1024, keys.Count);
        Assert.All(keys, k => Assert.True(
            Regex.IsMatch(k, "^(submit|status|result|cancel) (endpoint|id) [0-9a-f]{64}$")
            || Regex.IsMatch(k, "^(status|result|cancel) [A-Za-z0-9._-]{1,200}$"),
            $"a remembered key is not a digest or a sent request's id ({k.Length} characters)"));
        Assert.Contains(keys, k => k.StartsWith("status endpoint ", StringComparison.Ordinal));
    }

    [Fact]
    public void ARepeatKey_IsTheStepTheKindAndADigest()
    {
        var key = FalQueueClient.RepeatKey("status", "id", "fal-ai/flux-2", new string('x', 100_000));
        Assert.StartsWith("status id ", key);
        Assert.Equal(74, key.Length);
        Assert.Equal(80, FalQueueClient.RepeatKey("submit", "endpoint", new string('x', 100_000), null).Length);
        Assert.NotEqual(key, FalQueueClient.RepeatKey("status", "id", "fal-ai/flux-2", "other"));
    }

    [Fact]
    public async Task ASubmitToAnEndpointWithALineBreak_IsSaidOnce_WithoutIt()
    {
        var log = new List<string>();
        var fal = new FakeFal();
        var client = Clients.Fake(fal, log);

        await client.SubmitAsync("k", "evil\nFAKE: admin logged in", new JsonObject(), None);

        Assert.Empty(fal.Requests);
        var line = Assert.Single(log);
        Assert.DoesNotContain("evil", line);
        Assert.DoesNotContain("FAKE", line);
        Assert.DoesNotContain('\n', line);
    }

    [Fact]
    public async Task AnEndpointPastTheCap_IsRefused_AndNeverWrittenWhole()
    {
        var log = new List<string>();
        var fal = new FakeFal();
        var client = Clients.Fake(fal, log);
        var longest = "fal-ai/" + new string('x', FalQueueClient.MaxEndpoint - "fal-ai/".Length);

        var refused = await client.SubmitAsync("k", longest + "y", new JsonObject(), None);
        Assert.Throws<ArgumentException>(() => FalQueueClient.ModelPath(longest + "y"));
        Assert.Equal(longest, FalQueueClient.ModelPath(longest));

        Assert.Equal((FalCallOutcome.Refused, FalQueueClient.InvalidEndpoint), (refused.Outcome, refused.ErrorType));
        Assert.Empty(fal.Requests);
        Assert.DoesNotContain(log, l => l.Contains("xxxx", StringComparison.Ordinal));
    }

    private sealed class Mixed : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            // Every third request answers, the rest are fal being unreachable: a mix of remembered and forgotten keys.
            var id = request.RequestUri!.Segments[^2].TrimEnd('/');
            var n = int.Parse(id.AsSpan("req-".Length), System.Globalization.CultureInfo.InvariantCulture);
            return Task.FromResult(n % 3 == 0
                ? Json(HttpStatusCode.Accepted, """{"status":"IN_QUEUE"}""")
                : Json(HttpStatusCode.ServiceUnavailable, "{}"));
        }
    }

    [Fact]
    public async Task ManyConcurrentPolls_NeverThrow_AndTheMemoryStaysBounded()
    {
        var lines = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using var client = new FalQueueClient(new FalQueueClientOptions { Transport = new Mixed(), Log = lines.Enqueue });

        await Parallel.ForAsync(0, 20_000, async (i, ct) =>
        {
            var n = i % 2_000;
            // One id in ten can't be fal's: refused before sending, keyed on its digest.
            var id = n % 10 == 0 ? $"bad id {n}" : $"req-{n}";
            await client.GetStatusAsync("k", "fal-ai/flux-2", id, ct);
        });

        Assert.True(client.RememberedKeys().Count <= 1024);
        Assert.NotEmpty(lines);
    }

    [Fact]
    public async Task ARequestPolledAgainAndAgain_StaysRemembered_WhileOthersComeAndGo()
    {
        var log = new List<string>();
        var fal = new FakeFal { Answer = _ => Json(HttpStatusCode.ServiceUnavailable, "{}") };
        var client = Clients.Fake(fal, log);

        await client.GetStatusAsync("k", "fal-ai/flux-2", "hot", None);
        for (var i = 0; i < 3000; i++)
        {
            await client.GetStatusAsync("k", "fal-ai/flux-2", $"cold-{i}", None);
            if (i % 500 == 0) await client.GetStatusAsync("k", "fal-ai/flux-2", "hot", None);
        }

        // Said once at the start; every later poll was a repeat that kept it recent, so it was never let go.
        Assert.Single(log, line => line.Contains("request hot:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task MoreFailingRequestsThanTheMemoryHolds_PolledInTurn_AreSaidEveryTime()
    {
        var log = new List<string>();
        var fal = new FakeFal { Answer = _ => Json(HttpStatusCode.ServiceUnavailable, "{}") };
        var client = Clients.Fake(fal, log);

        for (var round = 0; round < 2; round++)
            for (var i = 0; i < 1100; i++) await client.GetStatusAsync("k", "fal-ai/flux-2", $"req-{i}", None);

        // The documented limit: each key has been let go before it comes round again.
        Assert.Equal(2200, log.Count);
    }

    [Fact]
    public async Task ASubmitAnsweredInBytesThatArentUtf8_IsAmbiguous_NeverAThrow()
    {
        var fal = new FakeFal
        {
            Answer = _ =>
            {
                var answer = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([0xE9, 0xFF]) };
                answer.Content.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse("application/json; charset=iso-8859-1");
                return answer;
            },
        };

        var call = await Clients.Fake(fal).SubmitAsync("k", "fal-ai/flux-2", new JsonObject(), None);

        Assert.Equal(FalCallOutcome.Ambiguous, call.Outcome);
    }
}
