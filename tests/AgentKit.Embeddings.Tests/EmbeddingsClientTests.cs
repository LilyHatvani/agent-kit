using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
namespace AgentKit.Embeddings.Tests;

/// <summary>
/// The client's contract against <see cref="FakeEmbeddingProvider"/>, a real HTTP server on loopback: no host, no
/// database, nothing leaves the machine.
/// </summary>
public sealed class EmbeddingsClientTests : IAsyncLifetime
{
    private const string Key = "sk-kit-test-4b1d";
    private FakeEmbeddingProvider _fake = null!;
    private readonly ConcurrentQueue<string> _log = new();

    public async ValueTask InitializeAsync() => _fake = await FakeEmbeddingProvider.StartAsync();

    public ValueTask DisposeAsync() => _fake.DisposeAsync();

    private EmbeddingsClient Client(int? batch = null, int? dims = null, TimeSpan? timeout = null, string key = Key) => new(new EmbeddingsClientOptions
    {
        BaseUrl = new Uri(_fake.BaseUrl), ApiKey = key, Model = FakeEmbeddingProvider.Model, BatchSize = batch, Dimensions = dims,
        Timeout = timeout, Log = _log.Enqueue,
    });

    [Fact]
    public async Task Ok_GivesOneUnitVectorPerText_InInputOrder_SendingTheKeyAsABearerAndBatchesInTurn()
    {
        using var client = Client(batch: 2, dims: 64);
        string[] texts = ["passkey login", "thumbnail gallery", "kiln glaze", "deploy railway", "invoice billing"];

        var r = await client.EmbedAsync(texts, CancellationToken.None);

        Assert.Equal(EmbeddingsOutcome.Ok, r.Outcome);
        Assert.Equal(5, r.Vectors!.Length);
        Assert.All(r.Vectors, v => Assert.Equal(1.0, EmbeddingVectors.Cosine(v, v), 4));
        var expected = EmbeddingVectors.Normalised(FakeEmbeddingProvider.VectorOf("kiln glaze").Select(x => (float)x).ToArray())!;
        Assert.Equal(1.0, EmbeddingVectors.Cosine(r.Vectors[2], expected), 4);
        Assert.Equal(3, _fake.RequestCount); // 2 + 2 + 1
        Assert.All(_fake.Requests, q => Assert.Equal($"Bearer {Key}", q.Authorization));
        Assert.Equal(texts, _fake.Requests.SelectMany(q => q.Inputs));
        Assert.Empty(_log);

        var one = await client.EmbedOneAsync("passkey password", CancellationToken.None);
        Assert.True(EmbeddingVectors.Cosine(one.Vectors![0], r.Vectors[0]) > 0.8); // near in meaning, by the fake's design
        Assert.True(EmbeddingVectors.Cosine(one.Vectors![0], r.Vectors[2]) < 0.2);
    }

    [Theory]
    [InlineData(FakeEmbeddingProvider.Behaviour.Unauthorized, EmbeddingsOutcome.Unauthorized, 401)]
    [InlineData(FakeEmbeddingProvider.Behaviour.Down, EmbeddingsOutcome.ProviderError, 503)]
    [InlineData(FakeEmbeddingProvider.Behaviour.BadRequest, EmbeddingsOutcome.BadRequest, 400)]
    [InlineData(FakeEmbeddingProvider.Behaviour.Malformed, EmbeddingsOutcome.ProviderError, 200)]
    public async Task AFailure_IsAnOutcomeWithItsStatus_NeverAnException_AndSaysNothingOfTheProvidersText(
        FakeEmbeddingProvider.Behaviour mode, EmbeddingsOutcome outcome, int status)
    {
        using var client = Client();
        _fake.Mode = mode;
        var r = await client.EmbedAsync(["passkey one", "passkey two"], CancellationToken.None);
        Assert.Equal(outcome, r.Outcome);
        Assert.Equal(status, r.Status);
        Assert.Null(r.Vectors);
        var line = Assert.Single(_log);
        Assert.DoesNotContain("passkey", line);
        Assert.DoesNotContain(Key, line);
        Assert.DoesNotContain("echo of the input", line);

        await client.EmbedAsync(["passkey three"], CancellationToken.None); // the same failure again: said once
        Assert.Single(_log);
    }

    [Fact]
    public async Task RateLimited_CarriesTheProvidersRetryAfter()
    {
        using var client = Client();
        _fake.Mode = FakeEmbeddingProvider.Behaviour.RateLimited;
        _fake.RetryAfterSeconds = 42;
        var r = await client.EmbedOneAsync("anything", CancellationToken.None);
        Assert.Equal(EmbeddingsOutcome.RateLimited, r.Outcome);
        Assert.Equal(TimeSpan.FromSeconds(42), r.RetryAfter);
        Assert.True(r.Transient);
        Assert.Equal("rate_limited", r.Reason);
    }

    [Fact]
    public async Task ASlowProvider_IsATimeout_WithinTheCallsOwnBound()
    {
        using var client = Client(timeout: TimeSpan.FromSeconds(20));
        _fake.Mode = FakeEmbeddingProvider.Behaviour.Slow;
        var sw = Stopwatch.StartNew();
        var r = await client.EmbedOneAsync("slow", TimeSpan.FromMilliseconds(300), CancellationToken.None);
        Assert.Equal(EmbeddingsOutcome.Timeout, r.Outcome);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(3), sw.Elapsed.ToString());
    }

    [Fact]
    public async Task NothingListening_IsUnreachable()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop(); // now nothing answers on it
        using var client = new EmbeddingsClient(new() { BaseUrl = new Uri($"http://127.0.0.1:{port}/v1"), ApiKey = Key, Model = "m" });
        Assert.Equal(EmbeddingsOutcome.Unreachable, (await client.EmbedOneAsync("x", CancellationToken.None)).Outcome);
    }

    [Fact]
    public async Task ARedirect_IsNeverFollowed_SoTheKeyGoesNowhereElse()
    {
        using var client = Client();
        _fake.Mode = FakeEmbeddingProvider.Behaviour.Redirect;
        var r = await client.EmbedOneAsync("redirected", CancellationToken.None);
        Assert.Equal(EmbeddingsOutcome.BadRequest, r.Outcome);
        Assert.Equal(0, _fake.RedirectTargetHits);
    }

    [Theory]
    [InlineData("bad\nkey")]
    [InlineData("")]
    [InlineData("key with space")]
    public async Task AKeyNoHeaderCanCarry_IsUnauthorized_AndSentNowhere(string key)
    {
        using var client = Client(key: key);
        Assert.Equal(EmbeddingsOutcome.Unauthorized, (await client.EmbedOneAsync("x", CancellationToken.None)).Outcome);
        Assert.Equal(0, _fake.RequestCount);
    }

    [Theory]
    [InlineData("http://embeddings.example/v1")]
    [InlineData("http://localhost:11434/v1")]
    [InlineData("ftp://127.0.0.1/v1")]
    [InlineData("https://user:pass@embeddings.example/v1")]
    [InlineData("https://embeddings.example/v1?key=1")]
    [InlineData("https://embeddings.example/v1#part")]
    [InlineData("https://@embeddings.example/v1")]
    [InlineData("http://@127.0.0.1:8080/v1")]
    public void ABaseUrlThatIsNotHttpsOrLoopback_IsRefusedAtConstruction(string url)
    {
        Assert.NotNull(EmbeddingsClient.Refusal(new Uri(url)));
        Assert.Throws<ArgumentException>(() => new EmbeddingsClient(new() { BaseUrl = new Uri(url), ApiKey = Key, Model = "m" }));
    }

    [Theory]
    [InlineData("https://dashscope-intl.aliyuncs.com/compatible-mode/v1")]
    [InlineData("http://127.0.0.1:11434/v1")]
    [InlineData("http://[::1]:8080/v1")]
    [InlineData("http://[::ffff:127.0.0.1]:8080/v1")]
    public void HttpsOrALoopbackLiteral_IsAccepted(string url) => Assert.Null(EmbeddingsClient.Refusal(new Uri(url)));

    [Fact]
    public void TheHelpers_CosineAndTextHash()
    {
        var a = EmbeddingVectors.Normalised([3f, 4f])!;
        Assert.Equal(1.0, EmbeddingVectors.Cosine(a, a), 6);
        Assert.Equal(0.0, EmbeddingVectors.Cosine(a, EmbeddingVectors.Normalised([-4f, 3f])!), 6);
        Assert.Null(EmbeddingVectors.Normalised([0f, 0f]));
        Assert.Throws<ArgumentException>(() => EmbeddingVectors.Cosine(a, new float[3]));
        Assert.Equal(EmbeddingVectors.TextHash("same"), EmbeddingVectors.TextHash("same"));
        Assert.NotEqual(EmbeddingVectors.TextHash("same"), EmbeddingVectors.TextHash("Same"));
        Assert.Equal(32, EmbeddingVectors.TextHash("").Length);
    }
}
