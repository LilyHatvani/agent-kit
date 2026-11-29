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

        var keys = client.RememberedKeys();
        Assert.Equal(1024, keys.Count);
        Assert.All(keys, k => Assert.True(k.Length <= 300, $"a remembered key is {k.Length} characters"));
    }

    [Fact]
    public void ARepeatKey_IsTheStepTheKindAndADigest()
    {
        var key = FalQueueClient.RepeatKey("status", "id", "fal-ai/flux-2", new string('x', 100_000));
        Assert.StartsWith("status id ", key);
        Assert.Equal("status id ".Length + 64, key.Length);
        Assert.NotEqual(key, FalQueueClient.RepeatKey("status", "id", "fal-ai/flux-2", "other"));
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
