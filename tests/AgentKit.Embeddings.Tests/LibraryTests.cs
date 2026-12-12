namespace AgentKit.Embeddings.Tests;

/// <summary>What the package adds as a library around the lifted cases: one loopback rule, argument checks, the caller's cancellation.</summary>
public sealed class LibraryTests : IAsyncLifetime
{
    private FakeEmbeddingProvider _fake = null!;

    public async ValueTask InitializeAsync() => _fake = await FakeEmbeddingProvider.StartAsync();

    public ValueTask DisposeAsync() => _fake.DisposeAsync();

    private EmbeddingsClient Client() =>
        new(new EmbeddingsClientOptions { BaseUrl = new Uri(_fake.BaseUrl), ApiKey = "sk-test", Model = FakeEmbeddingProvider.Model });

    [Theory]
    [InlineData("http://127.0.0.1:1/", true)]
    [InlineData("http://127.200.3.4/", true)]
    [InlineData("http://[::1]:8080/", true)]
    [InlineData("http://[::ffff:127.0.0.1]/", true)]
    [InlineData("http://localhost/", false)]
    [InlineData("http://0.0.0.0/", false)]
    [InlineData("http://[::]/", false)]
    [InlineData("http://[::127.0.0.1]/", false)]
    [InlineData("http://[64:ff9b::7f00:1]/", false)]
    [InlineData("http://[fe80::1%25eth0]/", false)]
    [InlineData("http://10.0.0.1/", false)]
    [InlineData("https://api.openai.com/v1", false)]
    [InlineData("http://[::ffff:10.0.0.1]/", false)]
    [InlineData("http://1.0.0.127/", false)]
    public void TheLoopbackRule_IsWhatItSays_AndAnswersAsAgentKitFalsDoes(string url, bool loopback)
    {
        var uri = new Uri(url);
        Assert.Equal(loopback, LoopbackAddress.IsLoopbackIpLiteral(uri));
        Assert.Equal(loopback, Fal.LoopbackAddress.IsLoopbackIpLiteral(uri));
    }

    [Fact]
    public async Task ATimeoutThatIsNotPositive_IsTheCallersMistake_AndNothingIsSent()
    {
        using var client = Client();
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.EmbedOneAsync("x", TimeSpan.Zero, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.EmbedAsync(["x"], TimeSpan.FromSeconds(-1), CancellationToken.None));
        Assert.Equal(0, _fake.RequestCount);
    }

    [Fact]
    public async Task TheCallersOwnCancellation_Throws()
    {
        using var client = Client();
        _fake.Mode = FakeEmbeddingProvider.Behaviour.Slow;
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.EmbedOneAsync("slow", cts.Token));
    }

    [Fact]
    public async Task AnEmptyText_IsABadRequest_AndNothingIsSent()
    {
        using var client = Client();
        Assert.Equal(EmbeddingsOutcome.BadRequest, (await client.EmbedAsync(["fine", ""], CancellationToken.None)).Outcome);
        Assert.Equal(EmbeddingsOutcome.BadRequest, (await client.EmbedAsync([], CancellationToken.None)).Outcome);
        Assert.Equal(0, _fake.RequestCount);
    }

    [Fact]
    public async Task TheInterface_ReachesTheSameCall()
    {
        using var client = Client();
        var r = await ThroughTheInterface(client);
        Assert.Equal(EmbeddingsOutcome.Ok, r.Outcome);
        Assert.Equal(FakeEmbeddingProvider.Dimensions, r.Vectors![0].Length);

        static Task<EmbeddingsResult> ThroughTheInterface(IEmbeddingsClient c) => c.EmbedOneAsync("kiln glaze", CancellationToken.None);
    }

    [Fact]
    public void TextHash_IsSha256OfTheUtf8_WithNoNormalisation()
    {
        Assert.Equal("BA7816BF8F01CFEA414140DE5DAE2223B00361A396177A9CB410FF61F20015AD", Convert.ToHexString(EmbeddingVectors.TextHash("abc")));
        Assert.NotEqual(EmbeddingVectors.TextHash("a\r\nb"), EmbeddingVectors.TextHash("a\nb"));
        Assert.NotEqual(EmbeddingVectors.TextHash("\u00e9"), EmbeddingVectors.TextHash("e\u0301"));
        Assert.Equal(EmbeddingVectors.TextHash("a\uD800b"), EmbeddingVectors.TextHash("a\uFFFDb"));
    }

    [Fact]
    public void Cosine_IsTheDotProduct_AndANaNPropagates()
    {
        Assert.Equal(25.0, EmbeddingVectors.Cosine([3f, 4f], [3f, 4f]), 6);
        Assert.True(double.IsNaN(EmbeddingVectors.Cosine([float.NaN, 1f], [1f, 0f])));
    }
}
