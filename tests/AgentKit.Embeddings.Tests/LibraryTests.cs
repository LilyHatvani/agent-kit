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
    [InlineData("http://127.0.0.1:1/")]
    [InlineData("http://127.200.3.4/")]
    [InlineData("http://[::1]:8080/")]
    [InlineData("http://[::ffff:127.0.0.1]/")]
    [InlineData("http://localhost/")]
    [InlineData("http://0.0.0.0/")]
    [InlineData("http://[::]/")]
    [InlineData("http://[::127.0.0.1]/")]
    [InlineData("http://[64:ff9b::7f00:1]/")]
    [InlineData("http://[fe80::1%25eth0]/")]
    [InlineData("http://10.0.0.1/")]
    [InlineData("https://api.openai.com/v1")]
    public void TheLoopbackRule_AnswersAsAgentKitFalsDoes(string url)
    {
        var uri = new Uri(url);
        Assert.Equal(Fal.LoopbackAddress.IsLoopbackIpLiteral(uri), LoopbackAddress.IsLoopbackIpLiteral(uri));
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
}
