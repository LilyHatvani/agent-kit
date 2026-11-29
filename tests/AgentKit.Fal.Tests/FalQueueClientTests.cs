using System.Net;
using System.Text.Json.Nodes;
using static AgentKit.Fal.Tests.FakeFal;

namespace AgentKit.Fal.Tests;

/// <summary>
/// The fal queue client against an in-process transport (fal's answers as a test writes them) and, where only the
/// real transport can show it (a redirect, a timeout, an exchange that broke off), against a loopback server of
/// the test's own. Ported from the vision studio's FalQueueClientTests (themselves built on Echo of Dreams' outcome
/// cases); what only Echo of Dreams' copy did is in FalEchoOfDreamsTests. No test can reach a host that is not this
/// machine (Clients).
/// </summary>
public sealed class FalQueueClientTests
{
    private static readonly CancellationToken None = CancellationToken.None;
    private static readonly string[] MockRequestLines = ["POST /fal-ai/nano-banana/edit HTTP/1.1", "GET /fal-ai/nano-banana/requests/m1/status HTTP/1.1"];
    private static JsonObject Prompt(string text) => new() { ["prompt"] = text };

    // --- the queue's shape ---

    [Fact]
    public async Task Submit_PostsTheInputToTheWholeEndpoint_WithTheKey_AndAnswersTheRequestIdAndFalsAddresses()
    {
        var fal = new FakeFal { Answer = _ => Json(HttpStatusCode.OK, """{"request_id":"764cabcf-b745","status_url":"https://queue.fal.run/fal-ai/nano-banana/requests/764cabcf-b745/status","response_url":"https://queue.fal.run/fal-ai/nano-banana/requests/764cabcf-b745","cancel_url":"https://queue.fal.run/fal-ai/nano-banana/requests/764cabcf-b745/cancel","queue_position":0}""") };

        var call = await Clients.Fake(fal).SubmitAsync("sk-fal", "fal-ai/nano-banana/edit", Prompt("a lighthouse"), None);

        Assert.Equal(FalCallOutcome.Ok, call.Outcome);
        Assert.Equal(new FalSubmitted("764cabcf-b745", "https://queue.fal.run/fal-ai/nano-banana/requests/764cabcf-b745/status",
            "https://queue.fal.run/fal-ai/nano-banana/requests/764cabcf-b745", "https://queue.fal.run/fal-ai/nano-banana/requests/764cabcf-b745/cancel"), call.Value);
        var sent = Assert.Single(fal.Requests);
        Assert.Equal(HttpMethod.Post, sent.Method);
        Assert.Equal("https://queue.fal.run/fal-ai/nano-banana/edit", sent.Uri.ToString());
        Assert.Equal("Key sk-fal", sent.Authorization);
        Assert.Equal("a lighthouse", (string?)JsonNode.Parse(sent.Body!)!["prompt"]);
        // Nothing that shortens how long fal keeps the result, or stops fal retrying on its side.
        Assert.DoesNotContain(sent.Headers, h => h.StartsWith("X-Fal-", StringComparison.OrdinalIgnoreCase));
        Assert.Null(JsonNode.Parse(sent.Body!)!["sync_mode"]);
    }

    [Theory]
    [InlineData("openai/gpt-image-2", "openai/gpt-image-2")]
    [InlineData("fal-ai/nano-banana/edit", "fal-ai/nano-banana")]
    [InlineData("fal-ai/bria/background/remove", "fal-ai/bria")]
    public async Task StatusResultAndCancel_UseOwnerAndAppOnly_NeverTheAddressesFalAnswered(string endpoint, string app)
    {
        var fal = new FakeFal
        {
            Answer = r => r.RequestUri!.AbsolutePath.EndsWith("/status", StringComparison.Ordinal) ? Json(HttpStatusCode.Accepted, """{"status":"IN_PROGRESS"}""")
                : r.Method == HttpMethod.Put ? Json(HttpStatusCode.OK, "{}")
                : r.Method == HttpMethod.Post ? Json(HttpStatusCode.OK, """{"request_id":"req-9","status_url":"https://elsewhere.example/status","response_url":"https://elsewhere.example/r","cancel_url":"https://elsewhere.example/c"}""")
                : Json(HttpStatusCode.OK, """{"images":[{"url":"https://v3.fal.media/a.png"}]}"""),
        };
        var client = Clients.Fake(fal);

        var submitted = await client.SubmitAsync("k", endpoint, Prompt("x"), None);
        var status = await client.GetStatusAsync("k", endpoint, submitted.Value!.RequestId, None);
        var result = await client.GetResultAsync("k", endpoint, "req-9", None);
        var cancel = await client.CancelAsync("k", endpoint, "req-9", None);

        Assert.Equal((FalCallOutcome.Ok, FalJobPhase.InProgress), (status.Outcome, status.Value!.Phase));
        Assert.Equal("https://v3.fal.media/a.png", (string?)result.Value!.Raw["images"]![0]!["url"]);
        Assert.Equal(FalCancel.Removed, cancel.Value);
        Assert.Equal(new[] { $"https://queue.fal.run/{endpoint}", $"https://queue.fal.run/{app}/requests/req-9/status", $"https://queue.fal.run/{app}/requests/req-9", $"https://queue.fal.run/{app}/requests/req-9/cancel" },
            fal.Requests.Select(r => r.Uri.ToString()));
        Assert.Equal(new[] { HttpMethod.Post, HttpMethod.Get, HttpMethod.Get, HttpMethod.Put }, fal.Requests.Select(r => r.Method));
        Assert.All(fal.Requests, r => Assert.Equal("Key k", r.Authorization));
    }

    [Theory]
    [InlineData(202, """{"status":"IN_QUEUE","queue_position":3}""", FalJobPhase.InQueue, 3)]
    [InlineData(202, """{"status":"IN_PROGRESS","logs":[]}""", FalJobPhase.InProgress, null)]
    [InlineData(200, """{"status":"COMPLETED","metrics":{"inference_time":1.2}}""", FalJobPhase.Completed, null)]
    public async Task Status_ReadsEachPhase(int code, string body, FalJobPhase phase, int? position)
    {
        var fal = new FakeFal { Answer = _ => Json((HttpStatusCode)code, body) };

        var status = await Clients.Fake(fal).GetStatusAsync("k", "fal-ai/flux-2", "r", None);

        Assert.Equal(FalCallOutcome.Ok, status.Outcome);
        Assert.Equal(new FalJobState(phase, false, null, position), status.Value);
    }

    [Fact]
    public async Task ACompletedRequestWithAnError_ReadsAsFailed_WithItsTypeOnly()
    {
        var fal = new FakeFal { Answer = _ => Json(HttpStatusCode.OK, """{"status":"COMPLETED","error":"Your prompt 'a secret thing' was flagged","error_type":"content_policy_violation"}""") };

        var status = await Clients.Fake(fal).GetStatusAsync("k", "fal-ai/flux-2", "r", None);

        Assert.Equal(new FalJobState(FalJobPhase.Completed, true, "content_policy_violation"), status.Value);
    }

    [Theory]
    [InlineData("""{"status":"COMPLETED","error":"The model crashed.","error_type":"the model crashed: see logs"}""")]
    [InlineData("""{"status":"COMPLETED","error":{"message":"x"}}""")]
    public async Task ACompletedRequestWithAnError_WhoseTypeIsNoPlainIdentifier_IsFailed_WithNoType(string body)
    {
        var fal = new FakeFal { Answer = _ => Json(HttpStatusCode.OK, body) };

        var status = await Clients.Fake(fal).GetStatusAsync("k", "fal-ai/flux-2", "r", None);

        Assert.Equal(new FalJobState(FalJobPhase.Completed, true, null), status.Value);
    }

    [Theory]
    [InlineData("""{"status":"FAILED"}""")]
    [InlineData("""{"state":"COMPLETED"}""")]
    [InlineData("""["COMPLETED"]""")]
    public async Task AStatusThatNamesNoPhase_IsTransient_ItIsAskedAgain(string body)
    {
        var fal = new FakeFal { Answer = _ => Json(HttpStatusCode.OK, body) };

        var status = await Clients.Fake(fal).GetStatusAsync("k", "fal-ai/flux-2", "r", None);

        Assert.Equal(FalCallOutcome.Transient, status.Outcome);
    }

    [Fact]
    public async Task Result_AnswersFalsBodyWhole()
    {
        var fal = new FakeFal { Answer = _ => Json(HttpStatusCode.OK, """{"image":{"url":"https://v3.fal.media/cut.png","width":8},"seed":42}""") };

        var result = await Clients.Fake(fal).GetResultAsync("k", "fal-ai/bria/background/remove", "r", None);

        Assert.Equal(FalCallOutcome.Ok, result.Outcome);
        Assert.Equal("""{"image":{"url":"https://v3.fal.media/cut.png","width":8},"seed":42}""", result.Value!.Raw.ToJsonString());
    }

    [Theory]
    [InlineData(400, FalCallOutcome.Refused)]   // still in progress (the runner reads it only once the status says completed)
    [InlineData(404, FalCallOutcome.NotFound)]  // unknown or expired
    [InlineData(422, FalCallOutcome.Refused)]   // the model refused
    [InlineData(499, FalCallOutcome.Refused)]   // cancelled
    [InlineData(500, FalCallOutcome.Transient)]
    public async Task Result_ShapesFalsAnswer(int code, FalCallOutcome expected)
    {
        var fal = new FakeFal { Answer = _ => Json((HttpStatusCode)code, """{"detail":[{"type":"content_policy_violation","msg":"refused"}]}""") };

        var result = await Clients.Fake(fal).GetResultAsync("k", "fal-ai/flux-2", "r", None);

        Assert.Equal((expected, code), (result.Outcome, result.HttpStatus));
    }

    // --- outcomes ---

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, FalCallOutcome.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden, FalCallOutcome.Unauthorized)]
    [InlineData(HttpStatusCode.NotFound, FalCallOutcome.NotFound)]
    [InlineData(HttpStatusCode.UnprocessableEntity, FalCallOutcome.Refused)]
    [InlineData(HttpStatusCode.BadRequest, FalCallOutcome.Refused)]
    [InlineData(HttpStatusCode.TooManyRequests, FalCallOutcome.Transient)]
    [InlineData(HttpStatusCode.BadGateway, FalCallOutcome.Transient)]          // a gateway that never reached fal: nothing was queued
    [InlineData(HttpStatusCode.ServiceUnavailable, FalCallOutcome.Transient)]
    [InlineData(HttpStatusCode.InternalServerError, FalCallOutcome.Ambiguous)] // fal may have queued (and will bill) it
    [InlineData(HttpStatusCode.GatewayTimeout, FalCallOutcome.Ambiguous)]
    [InlineData(HttpStatusCode.NotImplemented, FalCallOutcome.Ambiguous)]      // any 5xx but 502 and 503
    [InlineData(HttpStatusCode.HttpVersionNotSupported, FalCallOutcome.Ambiguous)]
    [InlineData((HttpStatusCode)522, FalCallOutcome.Ambiguous)]
    [InlineData(HttpStatusCode.RequestTimeout, FalCallOutcome.Ambiguous)]
    public async Task ASubmitsNonSuccessAnswer_IsShapedIntoItsOutcome_WithTheTypeNeverTheMessage(HttpStatusCode code, FalCallOutcome expected)
    {
        var fal = new FakeFal { Answer = _ => Json(code, """{"detail":[{"type":"value_error","msg":"prompt 'quoted words' too long"}]}""") };

        var call = await Clients.Fake(fal).SubmitAsync("k", "fal-ai/flux-2", new JsonObject(), None);

        Assert.Equal((expected, (int)code, "value_error"), (call.Outcome, call.HttpStatus, call.ErrorType));
    }

    [Theory]
    [InlineData("""{"detail":"Unprocessable","error_type":"image_too_large"}""", null, "image_too_large")]
    [InlineData("""{"detail":[{"msg":"no type here"},{"type":"content_policy_violation","msg":"flagged"}]}""", null, "content_policy_violation")]
    [InlineData("""{"detail":"Unprocessable"}""", "image_too_large", "image_too_large")]
    [InlineData("""{"detail":"Unprocessable","error_type":"Your prompt 'a secret' was flagged"}""", null, null)]
    [InlineData("""{"detail":[{"type":"a type with spaces and 'quotes'","msg":"x"}]}""", null, null)]
    [InlineData("<html>bad gateway</html>", null, null)]
    public async Task TheErrorType_IsFalsPlainIdentifier_FromTheBodyOrItsHeader_OrNothing(string body, string? header, string? expected)
    {
        var fal = new FakeFal
        {
            Answer = _ =>
            {
                var answer = Json(HttpStatusCode.UnprocessableEntity, body);
                if (header is not null) answer.Headers.Add("X-Fal-Error-Type", header);
                return answer;
            },
        };

        var call = await Clients.Fake(fal).SubmitAsync("k", "fal-ai/flux-2", new JsonObject(), None);

        Assert.Equal((FalCallOutcome.Refused, expected), (call.Outcome, call.ErrorType));
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.GatewayTimeout)]
    [InlineData(HttpStatusCode.NotImplemented)]
    [InlineData(HttpStatusCode.RequestTimeout)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task AReadThatFails_IsAlwaysTransient_ItCanBeAskedAgain(HttpStatusCode code)
    {
        var fal = new FakeFal { Answer = _ => Json(code, "{}") };

        var status = await Clients.Fake(fal).GetStatusAsync("k", "fal-ai/flux-2", "r", None);

        Assert.Equal(FalCallOutcome.Transient, status.Outcome);
    }

    [Theory]
    [InlineData("<html>gateway</html>")]
    [InlineData("""{"status_url":"https://queue.fal.run/x"}""")]   // a 2xx with no request id
    [InlineData("""{"request_id":"a/../../b"}""")]                  // a request id that is no plain token
    [InlineData("""{"request_id":""}""")]
    public async Task AnUnreadableSuccessOnASubmit_IsAmbiguous_FalMayHaveQueuedIt(string body)
    {
        var fal = new FakeFal { Answer = _ => Json(HttpStatusCode.OK, body) };

        var call = await Clients.Fake(fal).SubmitAsync("k", "fal-ai/flux-2", new JsonObject(), None);

        Assert.Equal(FalCallOutcome.Ambiguous, call.Outcome);
    }

    [Fact]
    public async Task AnAddressFalAnsweredThatIsNoHttpAddress_IsNotKept()
    {
        var fal = new FakeFal { Answer = _ => Json(HttpStatusCode.OK, """{"request_id":"r1","status_url":"file:///c:/windows","response_url":"https://user:pw@queue.fal.run/x","cancel_url":42}""") };

        var call = await Clients.Fake(fal).SubmitAsync("k", "fal-ai/flux-2", new JsonObject(), None);

        Assert.Equal(new FalSubmitted("r1", null, null, null), call.Value);
    }

    [Theory]
    [InlineData(HttpRequestError.ResponseEnded, FalCallOutcome.Ambiguous)]      // the request left; the answer broke off
    [InlineData(HttpRequestError.Unknown, FalCallOutcome.Ambiguous)]
    [InlineData(HttpRequestError.InvalidResponse, FalCallOutcome.Ambiguous)]
    [InlineData(HttpRequestError.ConnectionError, FalCallOutcome.Transient)]    // never sent
    [InlineData(HttpRequestError.NameResolutionError, FalCallOutcome.Transient)]
    [InlineData(HttpRequestError.SecureConnectionError, FalCallOutcome.Transient)]
    public async Task ASubmitThatFailsInFlight_IsAmbiguous_UnlessItNeverLeft(HttpRequestError error, FalCallOutcome expected)
    {
        var fal = new FakeFal { Answer = _ => throw new HttpRequestException(error, "the exchange failed") };

        var call = await Clients.Fake(fal).SubmitAsync("k", "fal-ai/flux-2", new JsonObject(), None);

        Assert.Equal(expected, call.Outcome);
    }

    [Fact]
    public async Task AReadThatFailsInFlight_IsTransient_ItCanBeAskedAgain()
    {
        var fal = new FakeFal { Answer = _ => throw new HttpRequestException(HttpRequestError.ResponseEnded, "broke off") };
        var client = Clients.Fake(fal);

        var status = await client.GetStatusAsync("k", "fal-ai/flux-2", "r", None);
        var result = await client.GetResultAsync("k", "fal-ai/flux-2", "r", None);
        var cancel = await client.CancelAsync("k", "fal-ai/flux-2", "r", None);

        Assert.Equal((FalCallOutcome.Transient, FalCallOutcome.Transient, FalCallOutcome.Transient), (status.Outcome, result.Outcome, cancel.Outcome));
    }

    [Fact]
    public async Task AnUnreadableSuccessOnARead_IsTransient_NotAnAnswer()
    {
        var fal = new FakeFal { Answer = _ => Json(HttpStatusCode.OK, "<html>gateway</html>") };

        var call = await Clients.Fake(fal).GetResultAsync("k", "fal-ai/flux-2", "r", None);

        Assert.Equal(FalCallOutcome.Transient, call.Outcome);
    }

    [Fact]
    public async Task TheCallersOwnCancellation_IsThrown_NotTakenForAnAnswer()
    {
        using var stop = new CancellationTokenSource();
        var fal = new FakeFal { Answer = _ => { stop.Cancel(); throw new TaskCanceledException(); } };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Clients.Fake(fal).SubmitAsync("k", "fal-ai/flux-2", new JsonObject(), stop.Token));
    }

    // --- cancel ---

    [Theory]
    [InlineData(200, FalCancel.Removed)]           // taken out of the queue
    [InlineData(202, FalCancel.Requested)]         // asked; it may still complete
    [InlineData(400, FalCancel.AlreadyCompleted)]
    [InlineData(404, FalCancel.NotFound)]
    public async Task Cancel_ReadsFalsAnswerByItsStatus(int code, FalCancel expected)
    {
        var fal = new FakeFal { Answer = _ => Json((HttpStatusCode)code, """{"status":"whatever fal says"}""") };

        var cancel = await Clients.Fake(fal).CancelAsync("k", "fal-ai/nano-banana/edit", "req-1", None);

        Assert.Equal((FalCallOutcome.Ok, expected, code), (cancel.Outcome, cancel.Value, cancel.HttpStatus));
        Assert.Equal(HttpMethod.Put, Assert.Single(fal.Requests).Method);
    }

    [Theory]
    [InlineData(401, FalCallOutcome.Unauthorized)]
    [InlineData(503, FalCallOutcome.Transient)]
    [InlineData(500, FalCallOutcome.Transient)]
    public async Task Cancel_ThatFalDidNotAnswer_IsNotTakenForACancel(int code, FalCallOutcome expected)
    {
        var fal = new FakeFal { Answer = _ => Json((HttpStatusCode)code, "{}") };

        var cancel = await Clients.Fake(fal).CancelAsync("k", "fal-ai/flux-2", "req-1", None);

        Assert.Equal(expected, cancel.Outcome);
    }

    // --- what is never sent ---

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task NoKey_SendsNothing(string key)
    {
        var fal = new FakeFal();

        var call = await Clients.Fake(fal).SubmitAsync(key, "fal-ai/flux-2", new JsonObject(), None);

        Assert.Equal(FalCallOutcome.Unauthorized, call.Outcome);
        Assert.Empty(fal.Requests);
    }

    [Theory]
    [InlineData("fal-id\nInjected: header")]
    [InlineData("fal-id\r\nx")]
    [InlineData("fal\0id")]
    [InlineData("fal\tid")]
    [InlineData("fal\u007fid")]
    [InlineData("fal-ïd")]
    public async Task AKeyNoHeaderCanCarry_IsAnsweredAsRefused_OnEveryCall_AndSentNowhere(string key)
    {
        var fal = new FakeFal();
        var client = Clients.Fake(fal);

        var submit = await client.SubmitAsync(key, "fal-ai/nano-banana/edit", Prompt("a lighthouse"), None);
        var status = await client.GetStatusAsync(key, "fal-ai/nano-banana/edit", "req-1", None);
        var result = await client.GetResultAsync(key, "fal-ai/nano-banana/edit", "req-1", None);
        var cancel = await client.CancelAsync(key, "fal-ai/nano-banana/edit", "req-1", None);

        Assert.All(new[] { submit.Outcome, status.Outcome, result.Outcome, cancel.Outcome }, o => Assert.Equal(FalCallOutcome.Unauthorized, o));
        Assert.Empty(fal.Requests);
    }

    [Theory]
    [InlineData("fal-ai")]
    [InlineData("fal-ai/../admin")]
    [InlineData("fal-ai/flux 2")]
    [InlineData("//evil.example/x")]
    [InlineData("https://evil.example/x")]
    [InlineData("fal-ai//x")]
    [InlineData("fal-ai/x?y=1")]
    [InlineData("fal-ai/x#y")]
    [InlineData("")]
    public async Task AnEndpointThatIsNotOwnerSlashApp_IsRefused_AndNothingIsSent(string endpoint)
    {
        var fal = new FakeFal();
        var client = Clients.Fake(fal);

        var submit = await client.SubmitAsync("k", endpoint, new JsonObject(), None);
        var status = await client.GetStatusAsync("k", endpoint, "r", None);
        var cancel = await client.CancelAsync("k", endpoint, "r", None);

        Assert.Equal((FalCallOutcome.Refused, FalQueueClient.InvalidEndpoint), (submit.Outcome, submit.ErrorType));
        Assert.Equal((FalCallOutcome.Refused, FalCallOutcome.Refused), (status.Outcome, cancel.Outcome));
        Assert.Empty(fal.Requests);
        Assert.Throws<ArgumentException>(() => FalQueueClient.ModelPath(endpoint));
        Assert.Throws<ArgumentException>(() => FalQueueClient.AppPath(endpoint));
    }

    [Theory]
    [InlineData("../../evil")]
    [InlineData("a b")]
    [InlineData("")]
    public async Task ARequestIdThatIsNoPlainToken_IsNotAsked_FalCannotKnowIt(string id)
    {
        var fal = new FakeFal();
        var client = Clients.Fake(fal);

        var status = await client.GetStatusAsync("k", "fal-ai/flux-2", id, None);
        var result = await client.GetResultAsync("k", "fal-ai/flux-2", id, None);
        var cancel = await client.CancelAsync("k", "fal-ai/flux-2", id, None);

        Assert.Equal((FalCallOutcome.NotFound, FalCallOutcome.NotFound, FalCancel.NotFound), (status.Outcome, result.Outcome, cancel.Value));
        Assert.Empty(fal.Requests);
    }

    // --- logs ---

    [Fact]
    public async Task ACallThatWasNotOk_IsLogged_WithTheEndpointStatusAndRequest_NeverThePromptBodyOrKey()
    {
        var log = new List<string>();
        var fal = new FakeFal
        {
            Answer = r => r.Method == HttpMethod.Post
                ? Json(HttpStatusCode.UnprocessableEntity, """{"detail":[{"type":"content_policy_violation","msg":"the lantern of Ondřej flagged"}]}""")
                : Json(HttpStatusCode.ServiceUnavailable, """{"detail":"the lantern of Ondřej is busy"}"""),
        };
        var client = Clients.Fake(fal, log);

        await client.SubmitAsync("sk-secret-4242", "fal-ai/nano-banana/edit", Prompt("the lantern of Ondřej"), None);
        await client.GetStatusAsync("sk-secret-4242", "fal-ai/nano-banana/edit", "req-77", None);

        Assert.Equal(2, log.Count);
        Assert.Contains("fal-ai/nano-banana/edit", log[0]);
        Assert.Contains("422", log[0]);
        Assert.Contains("content_policy_violation", log[0]);
        Assert.Contains("req-77", log[1]);
        Assert.Contains("503", log[1]);
        Assert.All(log, line =>
        {
            Assert.DoesNotContain("lantern", line);
            Assert.DoesNotContain("4242", line);
            Assert.DoesNotContain("error:", line, StringComparison.OrdinalIgnoreCase);
            Assert.StartsWith("fal ", line);
        });
    }

    [Fact]
    public async Task AReadFailingTheSameWayAgain_IsLoggedOnce_UntilItAnswersAgain()
    {
        var log = new List<string>();
        var answers = new Queue<HttpStatusCode>([HttpStatusCode.ServiceUnavailable, HttpStatusCode.ServiceUnavailable, HttpStatusCode.ServiceUnavailable, HttpStatusCode.Accepted, HttpStatusCode.ServiceUnavailable]);
        var fal = new FakeFal { Answer = _ => Json(answers.Dequeue(), """{"status":"IN_QUEUE"}""") };
        var client = Clients.Fake(fal, log);

        for (var i = 0; i < 5; i++) await client.GetStatusAsync("k", "fal-ai/flux-2", "req-5", None);

        Assert.Equal(2, log.Count); // the first of three alike, then again after the look that answered
        Assert.All(log, line => Assert.Contains("http 503", line));
    }

    // --- the address: fal's, or a loopback mock, nothing else ---

    [Theory]
    [InlineData("http://127.0.0.1:5199", "http://127.0.0.1:5199/")]
    [InlineData("http://127.0.0.1:5199/", "http://127.0.0.1:5199/")]
    [InlineData("https://127.0.0.1:8443/queue", "https://127.0.0.1:8443/queue/")]
    [InlineData("http://127.10.0.3:80/", "http://127.10.0.3/")]
    [InlineData("http://[::1]:5199/", "http://[::1]:5199/")]
    [InlineData("http://[::ffff:127.0.0.1]:5199/", "http://[::ffff:127.0.0.1]:5199/")]
    [InlineData("http://127.0.0.1:5199/?token=x#y", "http://127.0.0.1:5199/")]   // a query and a fragment are dropped: nothing rides along
    public void TheOverride_IsHonouredForALoopbackIpLiteral(string configured, string expected)
    {
        Assert.True(LoopbackAddress.TryParse(configured, out var address));
        Assert.Equal(expected, address.ToString());
        using var client = new FalQueueClient(new FalQueueClientOptions { LoopbackOverride = new Uri(configured), Transport = new FakeFal() });
        Assert.Equal(expected, client.QueueBase.ToString());
    }

    [Theory]
    [InlineData("http://localhost:5199/")]           // a name, even localhost, is not an IP literal
    [InlineData("http://LOCALHOST:5199/")]
    [InlineData("http://localhost.:5199/")]
    [InlineData("https://queue.fal.run.evil.example/")]
    [InlineData("https://evil.example/")]
    [InlineData("http://10.0.0.5:5199/")]
    [InlineData("http://192.168.1.1/")]
    [InlineData("http://0.0.0.0:5199/")]
    [InlineData("http://[::]:5199/")]
    [InlineData("http://[::127.0.0.1]:5199/")]       // the deprecated IPv4-compatible form, routed off the box
    [InlineData("http://[64:ff9b::7f00:1]:5199/")]   // NAT64
    [InlineData("http://[::1%25lo]:5199/")]          // a zone id
    [InlineData("http://[fe80::1%25eth0]:5199/")]
    [InlineData("http://user@127.0.0.1:5199/")]      // user info
    [InlineData("http://@127.0.0.1:5199/")]          // an empty one too
    [InlineData("ftp://127.0.0.1/")]
    [InlineData("file:///c:/x")]
    [InlineData("127.0.0.1:5199")]
    [InlineData("")]
    public void AnyOtherOverride_IsRefused_AndNoClientIsMade(string configured)
    {
        Assert.False(LoopbackAddress.TryParse(configured, out _));
        if (Uri.TryCreate(configured, UriKind.Absolute, out var uri))
            Assert.Throws<ArgumentException>(() => new FalQueueClient(new FalQueueClientOptions { LoopbackOverride = uri, Transport = new FakeFal() }));
    }

    [Fact]
    public void WithNoOverride_TheClientSpeaksToFalsQueueOnly()
    {
        using var client = new FalQueueClient(new FalQueueClientOptions { Transport = new FakeFal() });

        Assert.Equal("https://queue.fal.run/", client.QueueBase.ToString());
    }

    // --- the client's own transport, against a loopback server ---

    [Fact]
    public async Task WithTheOverride_EveryCallGoesToTheMock_OnTheSameOwnerAppPaths()
    {
        await using var mock = new LoopbackServer(r => (LoopbackServer.Then.Answer,
            r.StartsWith("POST", StringComparison.Ordinal) ? LoopbackServer.Response(200, """{"request_id":"m1"}""") : LoopbackServer.Response(202, """{"status":"IN_QUEUE","queue_position":0}""")));
        using var client = Clients.Real(mock.Address);

        var submit = await client.SubmitAsync("studio-mock-key", "fal-ai/nano-banana/edit", Prompt("x"), None);
        var status = await client.GetStatusAsync("studio-mock-key", "fal-ai/nano-banana/edit", "m1", None);

        Assert.Equal(("m1", FalJobPhase.InQueue, 0), (submit.Value!.RequestId, status.Value!.Phase, status.Value.QueuePosition));
        Assert.Equal(MockRequestLines, mock.Requests.Select(r => r.Split("\r\n")[0]));
        Assert.All(mock.Requests, r => Assert.Contains("Authorization: Key studio-mock-key", r));
        Assert.Contains("Connection: close", mock.Requests[0]); // a submit has a connection of its own, never a reused one
    }

    [Fact]
    public async Task ARedirect_IsNotFollowed_TheKeyGoesNowhereElse()
    {
        await using var elsewhere = new LoopbackServer(_ => (LoopbackServer.Then.Answer, LoopbackServer.Response(200, """{"status":"COMPLETED"}""")));
        await using var mock = new LoopbackServer(_ => (LoopbackServer.Then.Answer, LoopbackServer.Response(302, "{}", $"Location: {elsewhere.Address}fal-ai/x/requests/r/status\r\n")));
        using var client = Clients.Real(mock.Address);

        var status = await client.GetStatusAsync("k", "fal-ai/x", "r", None);
        var submit = await client.SubmitAsync("k", "fal-ai/x", Prompt("x"), None);

        Assert.Equal((FalCallOutcome.Refused, 302), (status.Outcome, status.HttpStatus));
        Assert.Equal((FalCallOutcome.Refused, 302), (submit.Outcome, submit.HttpStatus));
        Assert.Equal(0, elsewhere.Connections);
    }

    [Fact]
    public async Task ASubmitWithNoAnswerBeforeTheTimeout_IsAmbiguous_AReadIsTransient()
    {
        await using var mock = new LoopbackServer(_ => (LoopbackServer.Then.Hold, ""));
        using var client = Clients.Real(mock.Address, TimeSpan.FromSeconds(1));

        var submit = await client.SubmitAsync("k", "fal-ai/x", Prompt("x"), None);
        var status = await client.GetStatusAsync("k", "fal-ai/x", "r", None);

        Assert.True(mock.Received.Task.IsCompleted); // the submit reached the server: it was sent
        Assert.Equal((FalCallOutcome.Ambiguous, FalCallOutcome.Transient), (submit.Outcome, status.Outcome));
    }

    [Fact]
    public async Task ASubmitWhoseConnectionBreaksAfterItWasSent_IsAmbiguous_AReadIsTransient()
    {
        await using var mock = new LoopbackServer(_ => (LoopbackServer.Then.Close, ""));
        using var client = Clients.Real(mock.Address);

        var submit = await client.SubmitAsync("k", "fal-ai/x", Prompt("x"), None);
        var status = await client.GetStatusAsync("k", "fal-ai/x", "r", None);

        // The submit was read whole by the server, once: never sent again. (The transport may ask a read again on its own.)
        Assert.Single(mock.Requests, r => r.StartsWith("POST ", StringComparison.Ordinal));
        Assert.Contains(mock.Requests, r => r.StartsWith("GET ", StringComparison.Ordinal));
        Assert.Equal((FalCallOutcome.Ambiguous, FalCallOutcome.Transient), (submit.Outcome, status.Outcome));
    }

    [Fact]
    public async Task ASubmitToAMockThatIsNotListening_IsTransient_ItNeverLeft()
    {
        Uri address;
        await using (var gone = new LoopbackServer(_ => (LoopbackServer.Then.Answer, ""))) address = gone.Address;
        using var client = Clients.Real(address);

        var submit = await client.SubmitAsync("k", "fal-ai/x", Prompt("x"), None);

        Assert.Equal(FalCallOutcome.Transient, submit.Outcome);
    }
}
