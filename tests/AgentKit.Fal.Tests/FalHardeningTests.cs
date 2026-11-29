using System.Net;
using System.Text.Json.Nodes;
using static AgentKit.Fal.Tests.FakeFal;

namespace AgentKit.Fal.Tests;

/// <summary>
/// What the package adds over both copies, after its adversary: an answer with a property given twice is unreadable
/// (never a throw after a submit was taken), the interface's short submit, the transports wrapped once each and a
/// supplied one left alone, the answer cap, a call refused before it is sent still logged, and Failed only on COMPLETED.
/// </summary>
public sealed class FalHardeningTests
{
    private static readonly CancellationToken None = CancellationToken.None;

    [Fact]
    public async Task ASubmitAnsweredWithARequestIdGivenTwice_IsAmbiguous_NeverAThrow()
    {
        var fal = new FakeFal { Answer = _ => Json(HttpStatusCode.OK, """{"request_id":"a","request_id":"b"}""") };

        var call = await Clients.Fake(fal).SubmitAsync("k", "fal-ai/flux-2", new JsonObject(), None);

        Assert.Equal(FalCallOutcome.Ambiguous, call.Outcome);
    }

    [Theory]
    [InlineData("""{"status":"COMPLETED","status":"IN_QUEUE"}""")]
    [InlineData("""{"images":[],"images":[{"url":"https://v3.fal.media/a.png"}]}""")]
    public async Task AReadAnsweredWithAPropertyGivenTwice_IsTransient(string body)
    {
        var fal = new FakeFal { Answer = _ => Json(HttpStatusCode.OK, body) };
        var client = Clients.Fake(fal);

        var status = await client.GetStatusAsync("k", "fal-ai/flux-2", "r", None);
        var result = await client.GetResultAsync("k", "fal-ai/flux-2", "r", None);

        Assert.Equal((FalCallOutcome.Transient, FalCallOutcome.Transient), (status.Outcome, result.Outcome));
    }

    [Fact]
    public async Task AnErrorBodyWithATypeGivenTwice_StillShapesTheOutcome_WithNoType()
    {
        var fal = new FakeFal { Answer = _ => Json(HttpStatusCode.UnprocessableEntity, """{"error_type":"a","error_type":"b"}""") };

        var call = await Clients.Fake(fal).SubmitAsync("k", "fal-ai/flux-2", new JsonObject(), None);

        Assert.Equal((FalCallOutcome.Refused, (string?)null), (call.Outcome, call.ErrorType));
    }

    private sealed class FiveArgumentFal : IFalQueueClient
    {
        public List<FalSubmitOptions?> Submits { get; } = [];

        public Task<FalCall<FalSubmitted>> SubmitAsync(string apiKey, string endpoint, JsonObject input, FalSubmitOptions? options, CancellationToken ct)
        {
            Submits.Add(options);
            return Task.FromResult(new FalCall<FalSubmitted>(FalCallOutcome.Ok, new FalSubmitted("r1", null, null, null)));
        }

        public Task<FalCall<FalJobState>> GetStatusAsync(string apiKey, string endpoint, string requestId, CancellationToken ct) => throw new NotSupportedException();
        public Task<FalCall<FalResult>> GetResultAsync(string apiKey, string endpoint, string requestId, CancellationToken ct) => throw new NotSupportedException();
        public Task<FalCall<FalCancel>> CancelAsync(string apiKey, string endpoint, string requestId, CancellationToken ct) => throw new NotSupportedException();
    }

    [Fact]
    public async Task AFakeThatOnlyImplementsTheFullSubmit_AnswersTheShortOne_WithNoOptions()
    {
        var fake = new FiveArgumentFal();
        IFalQueueClient client = fake;

        var call = await client.SubmitAsync("k", "fal-ai/flux-2", new JsonObject(), None);

        Assert.Equal("r1", call.Value!.RequestId);
        Assert.Same(FalSubmitOptions.None, Assert.Single(fake.Submits));
    }

    private sealed class Counting(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        public List<HttpMethod> Seen { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Seen.Add(request.Method);
            Assert.True(LoopbackAddress.IsLoopbackIpLiteral(request.RequestUri!), $"the client asked {request.RequestUri}, which is not on this machine");
            return base.SendAsync(request, ct);
        }
    }

    [Fact]
    public async Task TheClientsOwnTransports_AreEachWrappedOnce_ReadsInOneAndSubmitsInTheOther()
    {
        await using var mock = new LoopbackServer(r => (LoopbackServer.Then.Answer,
            r.StartsWith("POST", StringComparison.Ordinal) ? LoopbackServer.Response(200, """{"request_id":"m1"}""") : LoopbackServer.Response(202, """{"status":"IN_QUEUE"}""")));
        var wrappers = new List<Counting>();
        using var client = new FalQueueClient(new FalQueueClientOptions
        {
            LoopbackOverride = mock.Address,
            WrapTransport = own => { var c = new Counting(own); wrappers.Add(c); return c; },
        });

        await client.SubmitAsync("k", "fal-ai/x", new JsonObject(), None);
        await client.GetStatusAsync("k", "fal-ai/x", "m1", None);

        Assert.Equal(2, wrappers.Count);
        // The reads' transport is made first, the submits' second.
        Assert.Equal([HttpMethod.Get], wrappers[0].Seen);
        Assert.Equal([HttpMethod.Post], wrappers[1].Seen);
    }

    [Fact]
    public async Task ASuppliedTransport_IsTheCallersAndOutlivesTheClient()
    {
        var fal = new FakeFal { Answer = _ => Json(HttpStatusCode.Accepted, """{"status":"IN_QUEUE"}""") };
        using (var client = new FalQueueClient(new FalQueueClientOptions { Transport = fal }))
            await client.GetStatusAsync("k", "fal-ai/x", "r", None);

        using var again = new FalQueueClient(new FalQueueClientOptions { Transport = fal });
        var status = await again.GetStatusAsync("k", "fal-ai/x", "r", None);

        Assert.Equal(FalCallOutcome.Ok, status.Outcome);
    }

    [Fact]
    public async Task AnAnswerPastFourMebibytes_IsNotRead_ASubmitIsAmbiguous_AReadTransient()
    {
        var huge = "{\"request_id\":\"m1\",\"pad\":\"" + new string('x', 5 * 1024 * 1024) + "\"}";
        await using var mock = new LoopbackServer(_ => (LoopbackServer.Then.Answer, LoopbackServer.Response(200, huge)));
        using var client = Clients.Real(mock.Address);

        var submit = await client.SubmitAsync("k", "fal-ai/x", new JsonObject(), None);
        var status = await client.GetStatusAsync("k", "fal-ai/x", "m1", None);

        Assert.Equal((FalCallOutcome.Ambiguous, FalCallOutcome.Transient), (submit.Outcome, status.Outcome));
    }

    [Fact]
    public async Task ACallRefusedBeforeItIsSent_IsStillLogged_WithoutTheKeyOrWhatWasRefused()
    {
        var log = new List<string>();
        var fal = new FakeFal();
        var client = Clients.Fake(fal, log);

        await client.SubmitAsync("fal-id\nsecret-4242", "fal-ai/flux-2", new JsonObject(), None);
        await client.GetStatusAsync("k", "fal-ai/../admin", "evil-id", None);
        await client.GetResultAsync("k", "fal-ai/flux-2", "../../evil", None);

        Assert.Empty(fal.Requests);
        Assert.Equal(3, log.Count);
        Assert.Contains("submit fal-ai/flux-2", log[0]);
        Assert.Contains("Unauthorized", log[0]);
        Assert.Contains("Refused", log[1]);
        Assert.Contains("NotFound", log[2]);
        Assert.All(log, line =>
        {
            Assert.StartsWith("fal ", line);
            Assert.DoesNotContain("4242", line);
            Assert.DoesNotContain("admin", line);
            Assert.DoesNotContain("evil", line);
        });
    }

    [Theory]
    [InlineData("""{"status":"IN_PROGRESS","error":"x"}""", FalJobPhase.InProgress)]
    [InlineData("""{"status":"COMPLETED","error":null}""", FalJobPhase.Completed)]
    public async Task OnlyACompletedRequestWithAnError_IsFailed(string body, FalJobPhase phase)
    {
        var fal = new FakeFal { Answer = _ => Json(HttpStatusCode.OK, body) };

        var status = await Clients.Fake(fal).GetStatusAsync("k", "fal-ai/flux-2", "r", None);

        Assert.Equal(new FalJobState(phase, false), status.Value);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("http://127.0.0.1:5199/", false)]
    public void TheClientsOwnTransports_UseTheProxyForFalOnly_NeverForALoopbackMock(string? mock, bool useProxy)
    {
        var made = new List<HttpMessageHandler>();
        using var client = new FalQueueClient(new FalQueueClientOptions
        {
            LoopbackOverride = mock is null ? null : new Uri(mock),
            WrapTransport = own => { made.Add(own); return own; },
        });

        Assert.Equal(2, made.Count);
        Assert.All(made, h => Assert.Equal(useProxy, Assert.IsType<SocketsHttpHandler>(h).UseProxy));
    }

    [Fact]
    public async Task AnAnswerNamingACharsetNobodyKnows_IsReadAsUtf8_ASubmitFalTookIsKept()
    {
        static HttpResponseMessage Bogus(string json)
        {
            var answer = Json(HttpStatusCode.OK, json);
            answer.Content.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse("application/json; charset=bogus");
            return answer;
        }
        var fal = new FakeFal { Answer = r => r.Method == HttpMethod.Post ? Bogus("""{"request_id":"r1"}""") : Bogus("""{"status":"IN_PROGRESS"}""") };
        var client = Clients.Fake(fal);

        var submit = await client.SubmitAsync("k", "fal-ai/flux-2", new JsonObject(), None);
        var status = await client.GetStatusAsync("k", "fal-ai/flux-2", "r1", None);

        Assert.Equal((FalCallOutcome.Ok, "r1"), (submit.Outcome, submit.Value!.RequestId));
        Assert.Equal((FalCallOutcome.Ok, FalJobPhase.InProgress), (status.Outcome, status.Value!.Phase));
    }

    [Fact]
    public void TheBytesAreUtf8_ALeadingByteOrderMarkDropped()
    {
        Assert.Equal("{\"a\":\"ž\"}", FalQueueClient.Utf8([0xEF, 0xBB, 0xBF, .. "{\"a\":\"ž\"}"u8.ToArray()]));
        Assert.Equal("{}", FalQueueClient.Utf8("{}"u8.ToArray()));
    }

    [Fact]
    public async Task AResultWithAPropertyGivenTwiceInsideAPicture_IsTransient()
    {
        var fal = new FakeFal { Answer = _ => Json(HttpStatusCode.OK, """{"images":[{"url":"https://v3.fal.media/a.png","url":"https://v3.fal.media/b.png"}]}""") };

        var result = await Clients.Fake(fal).GetResultAsync("k", "fal-ai/flux-2", "r", None);

        Assert.Equal(FalCallOutcome.Transient, result.Outcome);
    }

    [Fact]
    public async Task ARequestIdThatCantBeFals_PolledTenTimes_IsSaidOnce()
    {
        var log = new List<string>();
        var client = Clients.Fake(new FakeFal(), log);

        for (var i = 0; i < 10; i++) await client.GetStatusAsync("k", "fal-ai/flux-2", "a b", None);
        for (var i = 0; i < 10; i++) await client.GetStatusAsync("k", "fal-ai/../x", "r", None);

        Assert.Equal(2, log.Count);
    }

    [Fact]
    public async Task PastTheMemorysBound_TheOldestRequestIsLetGo_TheRecentOnesStillSayOnce()
    {
        var log = new List<string>();
        var fal = new FakeFal { Answer = _ => Json(HttpStatusCode.ServiceUnavailable, "{}") };
        var client = Clients.Fake(fal, log);

        for (var i = 0; i < 1500; i++) await client.GetStatusAsync("k", "fal-ai/flux-2", $"req-{i}", None);
        Assert.Equal(1500, log.Count);

        // The last 1,024 are remembered: polled again, failing the same way, nothing new is said.
        for (var i = 1500 - 1024; i < 1500; i++) await client.GetStatusAsync("k", "fal-ai/flux-2", $"req-{i}", None);
        Assert.Equal(1500, log.Count);

        // The oldest was let go, so it is said once more (and remembered again).
        await client.GetStatusAsync("k", "fal-ai/flux-2", "req-0", None);
        await client.GetStatusAsync("k", "fal-ai/flux-2", "req-0", None);
        Assert.Equal(1501, log.Count);
    }

    [Theory]
    [InlineData("HTTP://127.0.0.1/", "http://127.0.0.1/")]
    [InlineData("http://127.1/", "http://127.0.0.1/")]
    public void ALoopbackLiteralInAnotherSpelling_IsAccepted_AsItsCanonicalAddress(string configured, string expected)
    {
        Assert.True(LoopbackAddress.TryParse(configured, out var address));
        Assert.Equal(expected, address.ToString());
    }

    [Theory]
    [InlineData("http://localhost/")]
    [InlineData("http://127.0.0.1.nip.io/")]
    [InlineData("http://u@127.0.0.1/")]
    [InlineData("http://127.0.0.1./")]
    public void ANameThatOnlyLooksLikeLoopback_IsRefused(string configured) =>
        Assert.False(LoopbackAddress.TryParse(configured, out _));
}
