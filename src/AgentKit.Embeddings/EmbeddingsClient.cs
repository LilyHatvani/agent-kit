using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AgentKit.Embeddings;

/// <summary>How an <see cref="EmbeddingsClient"/> is made. Base URL, key and model are required; the rest may be left out.</summary>
public sealed record EmbeddingsClientOptions
{
    /// <summary>The provider's OpenAI-compatible root, without <c>/embeddings</c>: https, or http(s) on a loopback IP literal (a local server or a test's mock).</summary>
    public required Uri BaseUrl { get; init; }

    /// <summary>The provider's key, sent as <c>Authorization: Bearer</c> to <see cref="BaseUrl"/> only.</summary>
    public required string ApiKey { get; init; }

    /// <summary>The model name the provider takes.</summary>
    public required string Model { get; init; }

    /// <summary>The vector length to ask for (<c>dimensions</c> in the request), where the model offers a choice; null: the model's own.</summary>
    public int? Dimensions { get; init; }

    /// <summary>How long one call may take; null: <see cref="EmbeddingsClient.DefaultTimeout"/>. A call may pass a shorter one.</summary>
    public TimeSpan? Timeout { get; init; }

    /// <summary>Texts per request; a longer batch is sent as several requests in turn. Null: <see cref="EmbeddingsClient.DefaultBatchSize"/> (DashScope's limit).</summary>
    public int? BatchSize { get; init; }

    /// <summary>The clock the timeouts run on; null: the system's.</summary>
    public TimeProvider? Clock { get; init; }

    /// <summary>What carries every request instead of the client's own transport (tests: an in-process fake).</summary>
    public HttpMessageHandler? Transport { get; init; }

    /// <summary>What the client's own transport is wrapped in, when <see cref="Transport"/> is null: a host's egress guard.</summary>
    public Func<HttpMessageHandler, HttpMessageHandler>? WrapTransport { get; init; }

    /// <summary>Where a call that did not answer Ok is said (one line: the outcome, the status, the latency, the count of texts; never a text, a body or the key). A repeat of the same outcome is said once.</summary>
    public Action<string>? Log { get; init; }
}

/// <summary>
/// <see cref="IEmbeddingsClient"/> over the OpenAI-compatible embeddings call: <c>POST {BaseUrl}/embeddings</c> with
/// <c>{ "model", "input": [texts], "encoding_format": "float" (, "dimensions") }</c>, answered by
/// <c>{ "data": [ { "index", "embedding": [numbers] } ] }</c>. OpenAI, Qwen's compatible mode (DashScope) and most providers
/// serve it, and so do local servers. Results are outcomes (<see cref="EmbeddingsResult"/>), never exceptions for what the
/// provider or the network did; only the caller's own cancellation throws.
/// <list type="bullet">
/// <item><b>The key goes to the base URL only.</b> Every request goes to <c>{BaseUrl}/embeddings</c>; no redirect is
/// followed (a 3xx is <see cref="EmbeddingsOutcome.BadRequest"/>), no cookie kept. The base URL is https, or http(s) on a
/// loopback IP literal, else construction throws. A loopback base is reached without the system proxy.</item>
/// <item><b>Vectors come back unit-length</b>, in input order, all of one length; an answer that is not one vector per
/// text (or holds a NaN, or a zero vector, or a property twice) is <see cref="EmbeddingsOutcome.ProviderError"/>.</item>
/// <item><b>The provider's text is never kept</b>: only its status. Answers are read up to 64 MiB.</item>
/// <item><b>Nothing is retried</b>: the caller decides when to ask again (<see cref="EmbeddingsResult.Transient"/>,
/// <see cref="EmbeddingsResult.RetryAfter"/>).</item>
/// </list>
/// One client is meant to live as long as the host (it owns its connection pool).
/// </summary>
public sealed class EmbeddingsClient : IEmbeddingsClient, IDisposable
{
    /// <summary>How long one request may take by default.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);

    /// <summary>Texts per request by default: DashScope's limit, which the others take too.</summary>
    public const int DefaultBatchSize = 10;

    private const int MaxAnswerBytes = 64 * 1024 * 1024;
    private static readonly JsonDocumentOptions Parsing = new() { AllowDuplicateProperties = false };

    private readonly HttpClient _http;
    private readonly EmbeddingsClientOptions _options;
    private readonly Uri _endpoint;
    private readonly TimeProvider _clock;
    private readonly Lock _logGate = new();
    private string? _lastSaid;

    /// <summary>A client for the provider <paramref name="options"/> names.</summary>
    /// <exception cref="ArgumentException">The base URL is neither https nor on a loopback IP literal, carries a user, a query or a fragment; or the model is empty; or a size is not positive.</exception>
    public EmbeddingsClient(EmbeddingsClientOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (Refusal(options.BaseUrl) is { } why) throw new ArgumentException(why, nameof(options));
        if (string.IsNullOrWhiteSpace(options.Model)) throw new ArgumentException("The model is required.", nameof(options));
        if (options.Dimensions is <= 0 || options.BatchSize is <= 0 || options.Timeout <= TimeSpan.Zero)
            throw new ArgumentException("Dimensions, batch size and timeout must be positive.", nameof(options));
        _options = options;
        _clock = options.Clock ?? TimeProvider.System;
        _endpoint = new Uri(options.BaseUrl.AbsoluteUri.TrimEnd('/') + "/embeddings");
        var own = options.Transport is null;
        var transport = options.Transport ?? (options.WrapTransport ?? (h => h))(new SocketsHttpHandler
        {
            UseProxy = !LoopbackAddress.IsLoopbackIpLiteral(options.BaseUrl), // a proxy would carry the key in clear to a local http server
            AllowAutoRedirect = false,
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        });
        _http = new HttpClient(transport, disposeHandler: own) { Timeout = System.Threading.Timeout.InfiniteTimeSpan, MaxResponseContentBufferSize = MaxAnswerBytes };
        _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("AgentKit.Embeddings", "1"));
    }

    /// <summary>Why a base URL is refused, or null when it is fine: https, or http(s) on a loopback IP literal; no user, query or fragment.</summary>
    public static string? Refusal(Uri? baseUrl)
    {
        if (baseUrl is null || !baseUrl.IsAbsoluteUri) return "The base URL must be an absolute URL.";
        if (baseUrl.Scheme is not ("https" or "http")) return "The base URL must be https.";
        if (baseUrl.Scheme == "http" && !LoopbackAddress.IsLoopbackIpLiteral(baseUrl))
            return "The base URL must be https, unless it is on a loopback IP literal (127.0.0.1 or [::1], not localhost).";
        if (baseUrl.UserInfo.Length > 0 || baseUrl.Query.Length > 0 || baseUrl.Fragment.Length > 0)
            return "The base URL must carry no user name, query or fragment.";
        return null;
    }

    /// <inheritdoc />
    public void Dispose() => _http.Dispose();

    /// <inheritdoc />
    public Task<EmbeddingsResult> EmbedOneAsync(string text, CancellationToken ct) => EmbedAsync([text], null, ct);

    /// <inheritdoc />
    public Task<EmbeddingsResult> EmbedOneAsync(string text, TimeSpan? timeout, CancellationToken ct) => EmbedAsync([text], timeout, ct);

    /// <inheritdoc />
    public Task<EmbeddingsResult> EmbedAsync(IReadOnlyList<string> texts, CancellationToken ct) => EmbedAsync(texts, null, ct);

    /// <summary>
    /// The vectors of <paramref name="texts"/>, in order: sent <c>BatchSize</c> at a time, in turn; the first batch that is not
    /// Ok is the answer for all. <paramref name="timeout"/> bounds each request (null: the options', else
    /// <see cref="DefaultTimeout"/>). An empty list, or an empty or null text, is <see cref="EmbeddingsOutcome.BadRequest"/>
    /// and nothing is sent.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="timeout"/> is not positive.</exception>
    public async Task<EmbeddingsResult> EmbedAsync(IReadOnlyList<string> texts, TimeSpan? timeout, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(texts);
        if (timeout is { } bound) ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(bound, TimeSpan.Zero, nameof(timeout));
        var clock = Stopwatch.StartNew();
        if (texts.Count == 0 || texts.Any(string.IsNullOrEmpty)) return Said(new EmbeddingsResult(EmbeddingsOutcome.BadRequest), texts.Count, clock);
        var size = _options.BatchSize ?? DefaultBatchSize;
        var all = new List<float[]>(texts.Count);
        for (var from = 0; from < texts.Count; from += size)
        {
            var one = await SendAsync(texts.Skip(from).Take(size).ToList(), timeout ?? _options.Timeout ?? DefaultTimeout, ct).ConfigureAwait(false);
            if (one.Outcome != EmbeddingsOutcome.Ok) return one;
            if (all.Count > 0 && one.Vectors![0].Length != all[0].Length)
                return Said(new EmbeddingsResult(EmbeddingsOutcome.ProviderError, Status: one.Status), texts.Count, clock); // batches of two lengths
            all.AddRange(one.Vectors!);
        }
        return new EmbeddingsResult(EmbeddingsOutcome.Ok, [.. all], 200);
    }

    private async Task<EmbeddingsResult> SendAsync(List<string> texts, TimeSpan timeout, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        // A key no header can carry is a refused key, sent nowhere.
        var key = _options.ApiKey?.Trim();
        if (string.IsNullOrEmpty(key) || key.Any(c => c is < '!' or > '~')) return Said(new EmbeddingsResult(EmbeddingsOutcome.Unauthorized), texts.Count, clock);

        var body = new JsonObject
        {
            ["model"] = _options.Model,
            ["input"] = new JsonArray(texts.Select(t => (JsonNode)t).ToArray()),
            ["encoding_format"] = "float",
        };
        if (_options.Dimensions is { } d) body["dimensions"] = d;
        using var request = new HttpRequestMessage(HttpMethod.Post, _endpoint)
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        using var bounded = new CancellationTokenSource(timeout, _clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, bounded.Token);
        HttpResponseMessage response;
        byte[] bytes;
        try
        {
            response = await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw; // the caller's own
        }
        catch (OperationCanceledException)
        {
            return Said(new EmbeddingsResult(EmbeddingsOutcome.Timeout), texts.Count, clock);
        }
        catch (HttpRequestException)
        {
            return Said(new EmbeddingsResult(EmbeddingsOutcome.Unreachable), texts.Count, clock);
        }
        using (response)
        {
            var status = (int)response.StatusCode;
            try
            {
                bytes = await response.Content.ReadAsByteArrayAsync(linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception e) when (e is OperationCanceledException or HttpRequestException or IOException)
            {
                return Said(new EmbeddingsResult(e is OperationCanceledException ? EmbeddingsOutcome.Timeout : EmbeddingsOutcome.Unreachable, Status: status),
                    texts.Count, clock);
            }
            EmbeddingsResult result = status switch
            {
                401 or 403 => new(EmbeddingsOutcome.Unauthorized, Status: status),
                429 => new(EmbeddingsOutcome.RateLimited, Status: status, RetryAfter: RetryAfter(response.Headers.RetryAfter)),
                408 => new(EmbeddingsOutcome.Timeout, Status: status),
                >= 500 => new(EmbeddingsOutcome.ProviderError, Status: status),
                >= 200 and < 300 => Parse(bytes, texts.Count) is { } vectors
                    ? new(EmbeddingsOutcome.Ok, vectors, status)
                    : new(EmbeddingsOutcome.ProviderError, Status: status),
                _ => new(EmbeddingsOutcome.BadRequest, Status: status), // another 4xx, or a redirect never followed
            };
            return result.Outcome == EmbeddingsOutcome.Ok ? Quiet(result) : Said(result, texts.Count, clock);
        }
    }

    private TimeSpan? RetryAfter(RetryConditionHeaderValue? header)
    {
        if (header?.Delta is { } delta && delta > TimeSpan.Zero) return delta;
        if (header?.Date is { } date && date - _clock.GetUtcNow() is var wait && wait > TimeSpan.Zero) return wait;
        return null;
    }

    /// <summary>The vectors of an answer, in input order and normalised, or null when it is not one finite, non-zero vector per text of one length.</summary>
    internal static float[][]? Parse(byte[] bytes, int count)
    {
        try
        {
            using var doc = JsonDocument.Parse(bytes, Parsing);
            if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("data", out var data)
                || data.ValueKind != JsonValueKind.Array || data.GetArrayLength() != count) return null;
            var vectors = new float[count][];
            var i = 0;
            foreach (var entry in data.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object) return null;
                var index = entry.TryGetProperty("index", out var ix) && ix.ValueKind == JsonValueKind.Number && ix.TryGetInt32(out var n) ? n : i;
                i++;
                if (index < 0 || index >= count || vectors[index] is not null) return null;
                if (!entry.TryGetProperty("embedding", out var numbers) || numbers.ValueKind != JsonValueKind.Array || numbers.GetArrayLength() == 0) return null;
                var v = new float[numbers.GetArrayLength()];
                var j = 0;
                foreach (var x in numbers.EnumerateArray())
                {
                    if (x.ValueKind != JsonValueKind.Number || !x.TryGetDouble(out var value) || !double.IsFinite(value)) return null;
                    v[j++] = (float)value;
                }
                vectors[index] = EmbeddingVectors.Normalised(v) ?? throw new JsonException("a zero vector");
            }
            return vectors.All(v => v.Length == vectors[0].Length) ? vectors : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private EmbeddingsResult Quiet(EmbeddingsResult ok)
    {
        lock (_logGate) _lastSaid = null;
        return ok;
    }

    private EmbeddingsResult Said(EmbeddingsResult result, int texts, Stopwatch clock)
    {
        if (_options.Log is not { } log) return result;
        var what = $"{result.Reason}{(result.Status is { } s ? $" (HTTP {s})" : "")}";
        lock (_logGate)
        {
            if (_lastSaid == what) return result;
            _lastSaid = what;
        }
        try
        {
            log($"embeddings {what} after {clock.ElapsedMilliseconds} ms for {texts} text(s), model {_options.Model}");
        }
        catch (Exception)
        {
            // A log that throws changes nothing.
        }
        return result;
    }
}
