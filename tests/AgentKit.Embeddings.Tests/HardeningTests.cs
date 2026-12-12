using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Text;
using Microsoft.AspNetCore.Http;

namespace AgentKit.Embeddings.Tests;

/// <summary>
/// The breaks an adversarial review found in 0.1.21, and the README's claims that had no test: each against
/// <see cref="FakeEmbeddingProvider"/> on loopback.
/// </summary>
public sealed class HardeningTests : IAsyncLifetime
{
    private const string Key = "sk-hardening-7c2e";
    private FakeEmbeddingProvider _fake = null!;
    private readonly ConcurrentQueue<string> _log = new();

    public async ValueTask InitializeAsync() => _fake = await FakeEmbeddingProvider.StartAsync();

    public ValueTask DisposeAsync() => _fake.DisposeAsync();

    private EmbeddingsClient Client(int? batch = null, int? dims = null, int? maxDims = null, TimeSpan? timeout = null,
        HttpMessageHandler? transport = null, Func<HttpMessageHandler, HttpMessageHandler>? wrap = null, TimeProvider? clock = null,
        Action<string>? log = null) => new(new EmbeddingsClientOptions
        {
            BaseUrl = new Uri(_fake.BaseUrl), ApiKey = Key, Model = FakeEmbeddingProvider.Model, BatchSize = batch, Dimensions = dims,
            MaxDimensions = maxDims, Timeout = timeout, Transport = transport, WrapTransport = wrap, Clock = clock, Log = log ?? _log.Enqueue,
        });

    private static string Vector(int length) => "[" + string.Join(',', Enumerable.Range(1, length).Select(i => i.ToString(CultureInfo.InvariantCulture))) + "]";

    // --- 1. compressed answers ---

    [Theory]
    [InlineData("gzip")]
    [InlineData("deflate")]
    [InlineData("br")]
    public async Task AGarbledCompressedAnswer_IsAProviderError_NeverAnException(string encoding)
    {
        using var client = Client();
        _fake.Custom = (ctx, _) =>
        {
            ctx.Response.Headers.ContentEncoding = encoding;
            return ctx.Response.Body.WriteAsync(new byte[] { 0x1f, 0x8b, 8, 0, 0, 0, 0, 0, 0, 3, 0xff, 0xff, 0xff, 0xff, 0, 0x13, 0x37 }).AsTask();
        };
        var r = await client.EmbedOneAsync("x", CancellationToken.None);
        Assert.Equal(EmbeddingsOutcome.ProviderError, r.Outcome);
        Assert.Equal(200, r.Status);
    }

    [Fact]
    public async Task AGarbledCompressedAnswer_ThroughAHostsDecompressingTransport_IsAProviderError()
    {
        using var transport = new SocketsHttpHandler { UseProxy = false, AutomaticDecompression = DecompressionMethods.All };
        using var client = Client(transport: transport);
        _fake.Custom = (ctx, _) =>
        {
            ctx.Response.Headers.ContentEncoding = "gzip";
            return ctx.Response.Body.WriteAsync(new byte[] { 0x1f, 0x8b, 8, 0, 0, 0, 0, 0, 0, 3, 0xff, 0xff, 0xff, 0xff, 0, 0x13, 0x37 }).AsTask();
        };
        var r = await client.EmbedOneAsync("x", CancellationToken.None);
        Assert.Equal(EmbeddingsOutcome.ProviderError, r.Outcome);
        Assert.Equal(EmbeddingsDetail.Malformed, r.Detail);
    }

    [Fact]
    public async Task ACompressedAnswer_IsNeverInflated()
    {
        using var client = Client();
        _fake.Custom = (ctx, inputs) =>
        {
            using var packed = new MemoryStream();
            using (var gz = new GZipStream(packed, CompressionLevel.SmallestSize, leaveOpen: true))
            {
                gz.Write(new byte[8 * 1024 * 1024].Select(_ => (byte)' ').ToArray()); // 8 MiB of spaces: a small bomb
                gz.Write(Encoding.UTF8.GetBytes(FakeEmbeddingProvider.AnswerFor(inputs)));
            }
            ctx.Response.Headers.ContentEncoding = "gzip";
            ctx.Response.ContentType = "application/json";
            return ctx.Response.Body.WriteAsync(packed.ToArray()).AsTask();
        };
        var r = await client.EmbedOneAsync("kiln", CancellationToken.None);
        Assert.Equal(EmbeddingsOutcome.ProviderError, r.Outcome);
        Assert.Equal(EmbeddingsDetail.Malformed, r.Detail);
        Assert.True(_fake.Headers.TryPeek(out var headers));
        Assert.False(headers.ContainsKey("Accept-Encoding"), "the client asked for a compressed answer");
    }

    // --- 2. the options never print the key ---

    [Fact]
    public void TheOptions_ToString_NeverPrintsTheKey()
    {
        var options = new EmbeddingsClientOptions { BaseUrl = new Uri("https://embeddings.example/v1"), ApiKey = Key, Model = "m", Dimensions = 8 };
        var printed = options.ToString();
        Assert.DoesNotContain(Key, printed, StringComparison.Ordinal);
        Assert.DoesNotContain(Key, $"{options}", StringComparison.Ordinal);
        Assert.Contains("embeddings.example", printed, StringComparison.Ordinal);
        Assert.Contains("Dimensions = 8", printed, StringComparison.Ordinal);
    }

    // --- 3. vector length and answer size ---

    [Fact]
    public async Task AVectorLongerThanMaxDimensions_IsAProviderError_BeforeItIsAllocated()
    {
        using var client = Client();
        _fake.Custom = (ctx, _) => FakeEmbeddingProvider.Write(ctx, "{\"data\":[{\"index\":0,\"embedding\":" + Vector(EmbeddingsClient.DefaultMaxDimensions + 1) + "}]}");
        var r = await client.EmbedOneAsync("x", CancellationToken.None);
        Assert.Equal(EmbeddingsOutcome.ProviderError, r.Outcome);
        Assert.Equal(EmbeddingsDetail.TooManyDimensions, r.Detail);
        Assert.Null(r.Vectors);
        Assert.Contains(_log, l => l.Contains(EmbeddingsDetail.TooManyDimensions, StringComparison.Ordinal));

        using var small = Client(maxDims: 8);
        _fake.Custom = (ctx, _) => FakeEmbeddingProvider.Write(ctx, "{\"data\":[{\"index\":0,\"embedding\":" + Vector(9) + "}]}");
        Assert.Equal(EmbeddingsDetail.TooManyDimensions, (await small.EmbedOneAsync("x", CancellationToken.None)).Detail);
    }

    [Fact]
    public async Task AHugeAnswer_IsRefusedWithinTheCallsTimeout()
    {
        using var client = Client();
        var huge = Encoding.ASCII.GetBytes("{\"data\":[{\"index\":0,\"embedding\":[1" + string.Concat(Enumerable.Repeat(",1", 10_000_000)) + "]}]}");
        _fake.Custom = (ctx, _) => { ctx.Response.ContentType = "application/json"; return ctx.Response.Body.WriteAsync(huge).AsTask(); };
        var sw = Stopwatch.StartNew();
        var r = await client.EmbedOneAsync("x", TimeSpan.FromMilliseconds(1500), CancellationToken.None);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(1.5), sw.Elapsed.ToString());
        Assert.Equal(EmbeddingsOutcome.ProviderError, r.Outcome);
        Assert.Equal(EmbeddingsDetail.AnswerTooLarge, r.Detail);
        Assert.Equal(200, r.Status);
    }

    [Fact]
    public async Task AnOverCapAnswerWithoutALength_IsAProviderError_TooLarge()
    {
        using var client = Client(maxDims: 16);
        _fake.Custom = async (ctx, _) =>
        {
            await ctx.Response.WriteAsync("{\"data\":[{\"index\":0,\"embedding\":[1");
            for (var i = 0; i < 200; i++) await ctx.Response.WriteAsync(new string(' ', 1024)); // chunked, no Content-Length
            await ctx.Response.WriteAsync("]}]}");
        };
        var r = await client.EmbedOneAsync("x", CancellationToken.None);
        Assert.Equal(EmbeddingsOutcome.ProviderError, r.Outcome);
        Assert.Equal(EmbeddingsDetail.AnswerTooLarge, r.Detail);
    }

    [Fact]
    public async Task AProviderThatIgnoresDimensions_IsOk_AndSaysBoth()
    {
        using var client = Client(dims: 8);
        var r = await client.EmbedOneAsync("kiln glaze", CancellationToken.None);
        Assert.Equal(EmbeddingsOutcome.Ok, r.Outcome);
        Assert.Equal(8, r.RequestedDimensions);
        Assert.Equal(FakeEmbeddingProvider.Dimensions, r.Vectors![0].Length);
        Assert.Equal(EmbeddingsDetail.DimensionsIgnored, r.Detail);
        Assert.Contains(_log, l => l.Contains(EmbeddingsDetail.DimensionsIgnored, StringComparison.Ordinal));

        using var honest = Client(dims: FakeEmbeddingProvider.Dimensions);
        var fine = await honest.EmbedOneAsync("kiln glaze", CancellationToken.None);
        Assert.Equal(FakeEmbeddingProvider.Dimensions, fine.RequestedDimensions);
        Assert.Null(fine.Detail);
    }

    // --- 4. one deadline per call ---

    [Fact]
    public async Task ABatchedCall_EndsWithinItsTimeout()
    {
        using var client = Client(batch: 2);
        _fake.Custom = async (ctx, inputs) => { await Task.Delay(400); await FakeEmbeddingProvider.Write(ctx, FakeEmbeddingProvider.AnswerFor(inputs)); };
        var sw = Stopwatch.StartNew();
        var r = await client.EmbedAsync(["a", "b", "c", "d", "e", "f", "g", "h", "i", "j"], TimeSpan.FromSeconds(1), CancellationToken.None);
        Assert.Equal(EmbeddingsOutcome.Timeout, r.Outcome);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(1.8), sw.Elapsed.ToString());
    }

    // --- 5. non-2xx answers are judged by their status ---

    [Fact]
    public async Task ARateLimitWithADrippingBody_IsRateLimited_WithItsRetryAfter_AtOnce()
    {
        using var client = Client();
        _fake.Custom = (ctx, _) => { ctx.Response.StatusCode = 429; ctx.Response.Headers.RetryAfter = "7"; return FakeEmbeddingProvider.Drip(ctx); };
        var sw = Stopwatch.StartNew();
        var r = await client.EmbedOneAsync("x", TimeSpan.FromSeconds(2), CancellationToken.None);
        Assert.Equal(EmbeddingsOutcome.RateLimited, r.Outcome);
        Assert.Equal(TimeSpan.FromSeconds(7), r.RetryAfter);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(1), sw.Elapsed.ToString());
    }

    [Fact]
    public async Task ARefusedKeyWithAnEndlessBody_IsUnauthorized_NotTransient()
    {
        using var client = Client();
        _fake.Custom = (ctx, _) => { ctx.Response.StatusCode = 401; return FakeEmbeddingProvider.Drip(ctx); };
        var r = await client.EmbedOneAsync("x", TimeSpan.FromSeconds(2), CancellationToken.None);
        Assert.Equal(EmbeddingsOutcome.Unauthorized, r.Outcome);
        Assert.False(r.Transient);
    }

    [Theory]
    [InlineData(403, EmbeddingsOutcome.Unauthorized)]
    [InlineData(408, EmbeddingsOutcome.Timeout)]
    [InlineData(404, EmbeddingsOutcome.BadRequest)]
    [InlineData(422, EmbeddingsOutcome.BadRequest)]
    [InlineData(500, EmbeddingsOutcome.ProviderError)]
    [InlineData(502, EmbeddingsOutcome.ProviderError)]
    public async Task AStatus_IsItsOutcome(int status, EmbeddingsOutcome outcome)
    {
        using var client = Client();
        _fake.Custom = (ctx, _) => FakeEmbeddingProvider.Write(ctx, "{\"error\":{\"message\":\"echo of the input\"}}", status);
        var r = await client.EmbedOneAsync("x", CancellationToken.None);
        Assert.Equal(outcome, r.Outcome);
        Assert.Equal(status, r.Status);
    }

    // --- 6. Retry-After ---

    [Theory]
    [InlineData("2147483647", 3600)]
    [InlineData("30", 30)]
    public async Task RetryAfter_IsClampedToAnHour(string header, int seconds)
    {
        using var client = Client();
        _fake.Custom = (ctx, _) => { ctx.Response.StatusCode = 429; ctx.Response.Headers.RetryAfter = header; return Task.CompletedTask; };
        var r = await client.EmbedOneAsync("x", CancellationToken.None);
        Assert.Equal(TimeSpan.FromSeconds(seconds), r.RetryAfter);
        Assert.Equal(TimeSpan.FromHours(1), EmbeddingsClient.MaxRetryAfter);
    }

    [Fact]
    public async Task RetryAfter_AsADate_IsTheWaitUntilThen()
    {
        using var client = Client();
        _fake.Custom = (ctx, _) =>
        {
            ctx.Response.StatusCode = 429;
            ctx.Response.Headers.RetryAfter = DateTimeOffset.UtcNow.AddSeconds(90).ToString("R", CultureInfo.InvariantCulture);
            return Task.CompletedTask;
        };
        var r = await client.EmbedOneAsync("x", CancellationToken.None);
        Assert.InRange(r.RetryAfter!.Value, TimeSpan.FromSeconds(85), TimeSpan.FromSeconds(91));
    }

    [Fact]
    public async Task RetryAfter_OnA503_IsCarried()
    {
        using var client = Client();
        _fake.Custom = (ctx, _) => { ctx.Response.StatusCode = 503; ctx.Response.Headers.RetryAfter = "30"; return Task.CompletedTask; };
        var r = await client.EmbedOneAsync("x", CancellationToken.None);
        Assert.Equal(EmbeddingsOutcome.ProviderError, r.Outcome);
        Assert.Equal(TimeSpan.FromSeconds(30), r.RetryAfter);
    }

    // --- 7. timeouts past the limit ---

    [Fact]
    public async Task ATimeoutBeyondTheTimerLimit_IsRefusedAtConstruction()
    {
        foreach (var t in new[] { TimeSpan.FromMinutes(11), TimeSpan.FromDays(60), TimeSpan.MaxValue })
            Assert.Throws<ArgumentOutOfRangeException>(() => Client(timeout: t));
        using var client = Client(timeout: EmbeddingsClient.MaxTimeout);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.EmbedOneAsync("x", TimeSpan.FromDays(60), CancellationToken.None));
        Assert.Equal(0, _fake.RequestCount);
    }

    // --- 8. claims that had no test ---

    [Fact]
    public async Task AShuffledIndex_PutsEachVectorAtItsText()
    {
        using var client = Client();
        _fake.Custom = (ctx, inputs) => FakeEmbeddingProvider.Write(ctx, FakeEmbeddingProvider.AnswerFor(inputs, [2, 0, 1]));
        string[] texts = ["passkey login", "kiln glaze", "invoice billing"];
        var r = await client.EmbedAsync(texts, CancellationToken.None);
        Assert.Equal(EmbeddingsOutcome.Ok, r.Outcome);
        for (var i = 0; i < texts.Length; i++)
        {
            var expected = EmbeddingVectors.Normalised(FakeEmbeddingProvider.VectorOf(texts[i]).Select(x => (float)x).ToArray())!;
            Assert.Equal(1.0, EmbeddingVectors.Cosine(r.Vectors![i], expected), 4);
        }
    }

    [Theory]
    [InlineData("{\"data\":[{\"index\":0,\"embedding\":[1,2],\"embedding\":[3,4]}]}", EmbeddingsDetail.Malformed)]
    [InlineData("{\"data\":[],\"data\":[{\"index\":0,\"embedding\":[1,2]}]}", EmbeddingsDetail.Malformed)]
    [InlineData("{\"data\":[{\"index\":0,\"embedding\":[1e400,1]}]}", EmbeddingsDetail.NotFinite)]
    [InlineData("{\"data\":[{\"index\":0,\"embedding\":[1e300,1]}]}", EmbeddingsDetail.NotFinite)]
    [InlineData("{\"data\":[{\"index\":0,\"embedding\":[\"NaN\",1]}]}", EmbeddingsDetail.Malformed)]
    [InlineData("{\"data\":[{\"index\":0,\"embedding\":[0,0,0]}]}", EmbeddingsDetail.ZeroVector)]
    [InlineData("{\"data\":[{\"index\":\"0\",\"embedding\":[1,2]}]}", EmbeddingsDetail.BadIndex)]
    [InlineData("{\"data\":[{\"index\":0.5,\"embedding\":[1,2]}]}", EmbeddingsDetail.BadIndex)]
    [InlineData("{\"data\":[{\"index\":3,\"embedding\":[1,2]}]}", EmbeddingsDetail.BadIndex)]
    [InlineData("{\"data\":[]}", EmbeddingsDetail.WrongCount)]
    [InlineData("{\"data\":[{\"index\":0,\"embedding\":[]}]}", EmbeddingsDetail.Malformed)]
    [InlineData("﻿{\"data\":[{\"index\":0,\"embedding\":[1,2]}]}", EmbeddingsDetail.Malformed)]
    [InlineData("{\"error\":{\"message\":\"quota\"}}", EmbeddingsDetail.Malformed)]
    public async Task AnUnreadableAnswer_IsAProviderError_WithItsDetail(string json, string detail)
    {
        using var client = Client();
        _fake.Custom = (ctx, _) => FakeEmbeddingProvider.Write(ctx, json);
        var r = await client.EmbedOneAsync("x", CancellationToken.None);
        Assert.Equal(EmbeddingsOutcome.ProviderError, r.Outcome);
        Assert.Equal(detail, r.Detail);
        Assert.Null(r.Vectors);
    }

    [Fact]
    public async Task TwoVectorsOfTwoLengths_InOneAnswerOrAcrossBatches_AreAProviderError()
    {
        using var client = Client(batch: 1);
        _fake.Custom = (ctx, _) => FakeEmbeddingProvider.Write(ctx, "{\"data\":[{\"index\":0,\"embedding\":" + Vector(_fake.RequestCount + 1) + "}]}");
        var r = await client.EmbedAsync(["a", "b"], CancellationToken.None);
        Assert.Equal(EmbeddingsOutcome.ProviderError, r.Outcome);
        Assert.Equal(EmbeddingsDetail.MixedLengths, r.Detail);

        using var one = Client();
        _fake.Custom = (ctx, _) => FakeEmbeddingProvider.Write(ctx, "{\"data\":[{\"index\":0,\"embedding\":[1,0]},{\"index\":1,\"embedding\":[0,1,1]}]}");
        var both = await one.EmbedAsync(["a", "b"], CancellationToken.None);
        Assert.Equal(EmbeddingsOutcome.ProviderError, both.Outcome);
        Assert.Equal(EmbeddingsDetail.MixedLengths, both.Detail);
    }

    [Fact]
    public async Task Ok_CarriesTheProvidersRealStatus()
    {
        using var client = Client();
        _fake.Custom = (ctx, inputs) => FakeEmbeddingProvider.Write(ctx, FakeEmbeddingProvider.AnswerFor(inputs), 203);
        var r = await client.EmbedOneAsync("kiln", CancellationToken.None);
        Assert.Equal(EmbeddingsOutcome.Ok, r.Outcome);
        Assert.Equal(203, r.Status);
    }

    [Theory]
    [InlineData(300)]
    [InlineData(301)]
    [InlineData(302)]
    [InlineData(303)]
    [InlineData(304)]
    [InlineData(305)]
    [InlineData(307)]
    [InlineData(308)]
    public async Task ARedirectToAnotherHost_IsNeverFollowed(int status)
    {
        using var client = Client();
        _fake.Custom = (ctx, _) =>
        {
            ctx.Response.StatusCode = status;
            ctx.Response.Headers.Location = _fake.OtherHost + "/v1/embeddings";
            return Task.CompletedTask;
        };
        var r = await client.EmbedOneAsync("x", CancellationToken.None);
        Assert.Equal(EmbeddingsOutcome.BadRequest, r.Outcome);
        Assert.Equal(status, r.Status);
        Assert.Equal(0, _fake.OtherHostHits);
    }

    [Fact]
    public async Task NoCookieIsKept()
    {
        using var client = Client();
        _fake.Custom = (ctx, inputs) => { ctx.Response.Headers.SetCookie = "session=abc; Path=/"; return FakeEmbeddingProvider.Write(ctx, FakeEmbeddingProvider.AnswerFor(inputs)); };
        await client.EmbedOneAsync("a", CancellationToken.None);
        await client.EmbedOneAsync("b", CancellationToken.None);
        Assert.All(_fake.Headers, h => Assert.False(h.ContainsKey("Cookie")));
        Assert.Equal(2, _fake.Headers.Count);
    }

    [Fact]
    public async Task ALogThatThrows_ChangesNothing()
    {
        using var client = Client(log: _ => throw new InvalidOperationException("the log is broken"));
        _fake.Mode = FakeEmbeddingProvider.Behaviour.Down;
        Assert.Equal(EmbeddingsOutcome.ProviderError, (await client.EmbedOneAsync("x", CancellationToken.None)).Outcome);
    }

    [Fact]
    public async Task TheSaidOnceRule_StartsOverAfterAnOk()
    {
        using var client = Client();
        _fake.Mode = FakeEmbeddingProvider.Behaviour.Down;
        await client.EmbedOneAsync("x", CancellationToken.None);
        await client.EmbedOneAsync("x", CancellationToken.None);
        Assert.Single(_log);
        _fake.Mode = FakeEmbeddingProvider.Behaviour.Normal;
        Assert.Equal(EmbeddingsOutcome.Ok, (await client.EmbedOneAsync("x", CancellationToken.None)).Outcome);
        _fake.Mode = FakeEmbeddingProvider.Behaviour.Down;
        await client.EmbedOneAsync("x", CancellationToken.None);
        Assert.Equal(2, _log.Count);
    }

    [Fact]
    public async Task AHostsTransport_IsNotDisposedByTheClient()
    {
        using var transport = new Tracking(new SocketsHttpHandler { UseProxy = false });
        using (var client = Client(transport: transport))
            Assert.Equal(EmbeddingsOutcome.Ok, (await client.EmbedOneAsync("x", CancellationToken.None)).Outcome);
        Assert.False(transport.Disposed);
        using var again = Client(transport: transport);
        Assert.Equal(EmbeddingsOutcome.Ok, (await again.EmbedOneAsync("x", CancellationToken.None)).Outcome);
        Assert.Equal(2, transport.Sent);
    }

    [Fact]
    public async Task WrapTransport_PutsTheHostsHandlerAroundTheClientsOwn()
    {
        Tracking? wrapper = null;
        using var client = Client(wrap: own => wrapper = new Tracking(own));
        Assert.Equal(EmbeddingsOutcome.Ok, (await client.EmbedOneAsync("x", CancellationToken.None)).Outcome);
        Assert.Equal(1, wrapper!.Sent);
    }

    [Fact]
    public async Task TheTimeProvider_RunsTheTimeout()
    {
        using var client = Client(timeout: TimeSpan.FromMinutes(1), clock: new Hurried(1000)); // a minute on that clock is 60 ms here
        _fake.Mode = FakeEmbeddingProvider.Behaviour.Slow;
        var sw = Stopwatch.StartNew();
        Assert.Equal(EmbeddingsOutcome.Timeout, (await client.EmbedOneAsync("x", CancellationToken.None)).Outcome);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(3), sw.Elapsed.ToString());
    }

    [Fact]
    public async Task ACallAfterDispose_Throws()
    {
        var client = Client();
        client.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => client.EmbedOneAsync("x", CancellationToken.None));
    }

    /// <summary>A handler that counts what it sends and knows whether it was disposed.</summary>
    private sealed class Tracking(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        public int Sent;
        public bool Disposed;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Sent);
            return base.SendAsync(request, ct);
        }

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }

    /// <summary>A clock whose timers run <c>factor</c> times faster than the system's.</summary>
    private sealed class Hurried(int factor) : TimeProvider
    {
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            TimeProvider.System.CreateTimer(callback, state, Scale(dueTime), Scale(period));

        private TimeSpan Scale(TimeSpan t) => t == global::System.Threading.Timeout.InfiniteTimeSpan ? t : t / factor;
    }
}
