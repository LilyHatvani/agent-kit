using System.Net;
using System.Text.Json.Nodes;
using static AgentKit.Fal.Tests.FakeFal;

namespace AgentKit.Fal.Tests;

/// <summary>
/// What Echo of Dreams' FalQueueClient did that the vision studio's did not, kept in the package: fal's start deadline on
/// a submit, the picture addresses and the provider's NSFW flag read off a result, <c>IsOk</c>, and EoD's own cases
/// (a three-segment model id, a key with a control character on every call).
/// </summary>
public sealed class FalEchoOfDreamsTests
{
    private static readonly CancellationToken None = CancellationToken.None;

    [Fact]
    public async Task ASubmitWithAStartDeadline_SendsItInSeconds_OnTheFullModelId()
    {
        var fal = new FakeFal { Answer = _ => Json(HttpStatusCode.OK, """{"request_id":"764cabcf-b745","status_url":"https://elsewhere.example/x"}""") };

        var call = await Clients.Fake(fal).SubmitAsync("sk-fal", "google/nano-banana-2.1", new JsonObject { ["prompt"] = "a lighthouse" },
            new FalSubmitOptions { StartTimeoutSeconds = 240 }, None);

        Assert.True(call.IsOk);
        Assert.Equal("764cabcf-b745", call.Value!.RequestId);
        var sent = Assert.Single(fal.Requests);
        Assert.Equal("https://queue.fal.run/google/nano-banana-2.1", sent.Uri.ToString());
        Assert.Equal("Key sk-fal", sent.Authorization);
        Assert.Equal("240", fal.StartTimeouts.Single());
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    [InlineData(-5)]
    public async Task NoStartDeadline_OrOneNotAboveZero_SendsNoHeader(int? seconds)
    {
        var fal = new FakeFal { Answer = _ => Json(HttpStatusCode.OK, """{"request_id":"r1"}""") };

        var call = await Clients.Fake(fal).SubmitAsync("k", "fal-ai/flux-2", new JsonObject(), new FalSubmitOptions { StartTimeoutSeconds = seconds }, None);

        Assert.True(call.IsOk);
        Assert.Equal([null], fal.StartTimeouts);
        Assert.DoesNotContain(fal.Requests[0].Headers, h => h.StartsWith("X-Fal-", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task TheInterfacesShortSubmit_IsTheSubmitWithNoOptions()
    {
        var fal = new FakeFal { Answer = _ => Json(HttpStatusCode.OK, """{"request_id":"r1"}""") };
        IFalQueueClient client = Clients.Fake(fal);

        var call = await client.SubmitAsync("k", "fal-ai/flux-2", new JsonObject(), None);

        Assert.Equal(("r1", FalCallOutcome.Ok), (call.Value!.RequestId, call.Outcome));
        Assert.Equal([null], fal.StartTimeouts);
    }

    [Fact]
    public async Task AResult_ReadsItsPictureAddressesInOrder_AndTheProviderFlag()
    {
        var fal = new FakeFal { Answer = _ => Json(HttpStatusCode.OK,
            """{"images":[{"url":"https://v3.fal.media/a.png"},{"url":""},{"nourl":1},"x",{"url":"https://v3.fal.media/b.png"}],"has_nsfw_concepts":[false,true]}""") };

        var result = await Clients.Fake(fal).GetResultAsync("k", "google/nano-banana-2.1/edit", "req-9", None);

        Assert.True(result.IsOk);
        Assert.Equal(["https://v3.fal.media/a.png", "https://v3.fal.media/b.png"], result.Value!.ImageUrls());
        Assert.True(result.Value.FlaggedNsfw());
        Assert.Equal("https://queue.fal.run/google/nano-banana-2.1/requests/req-9", fal.Requests[0].Uri.ToString());
    }

    [Theory]
    [InlineData("""{"images":[{"url":"https://v3.fal.media/a.png"}],"has_nsfw_concepts":[false]}""", false)]
    [InlineData("""{"images":[{"url":"https://v3.fal.media/a.png"}]}""", false)]
    [InlineData("""{"images":[{"url":"https://v3.fal.media/a.png"}],"has_nsfw_concepts":"true"}""", false)]
    [InlineData("""{"images":[{"url":"https://v3.fal.media/a.png"}],"has_nsfw_concepts":[0,"true",null]}""", false)]
    [InlineData("""{"images":[{"url":"https://v3.fal.media/a.png"}],"has_nsfw_concepts":[true]}""", true)]
    public void TheProviderFlag_IsATrueInTheArrayOnly(string body, bool flagged) =>
        Assert.Equal(flagged, new FalResult((JsonObject)JsonNode.Parse(body)!).FlaggedNsfw());

    [Theory]
    [InlineData("""{"images":[]}""")]
    [InlineData("""{"images":[{"url":""}]}""")]
    [InlineData("""{"seed":42}""")]
    [InlineData("""{"images":"https://v3.fal.media/a.png"}""")]
    public void AnAnswerNamingNoPicture_HasNoAddresses_TheCallerAsksAgain(string body) =>
        Assert.Empty(new FalResult((JsonObject)JsonNode.Parse(body)!).ImageUrls());

    [Fact]
    public void ASinglePictureModel_ReadsItsOneImage_WhenThereIsNoImagesArray()
    {
        Assert.Equal(["https://v3.fal.media/cut.png"], new FalResult((JsonObject)JsonNode.Parse("""{"image":{"url":"https://v3.fal.media/cut.png"}}""")!).ImageUrls());
        // With an images array, it alone counts.
        Assert.Empty(new FalResult((JsonObject)JsonNode.Parse("""{"images":[],"image":{"url":"https://v3.fal.media/cut.png"}}""")!).ImageUrls());
    }

    [Theory]
    [InlineData("fal-id\nInjected: header")]
    [InlineData("fal\0id")]
    public async Task AKeyWithAControlCharacter_IsRefused_OnASubmitWithADeadlineToo(string key)
    {
        var fal = new FakeFal();

        var submit = await Clients.Fake(fal).SubmitAsync(key, "google/nano-banana-2.1", new JsonObject { ["prompt"] = "a lighthouse" },
            new FalSubmitOptions { StartTimeoutSeconds = 240 }, None);

        Assert.Equal(FalCallOutcome.Unauthorized, submit.Outcome);
        Assert.False(submit.IsOk);
        Assert.Empty(fal.Requests);
    }
}
