using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AgentKit.Embeddings;

/// <summary>
/// How an <see cref="EmbeddingsClient"/> is made. Base URL, key and model are required; the rest may be left out.
/// <see cref="object.ToString"/> never prints the key.
/// </summary>
public sealed record EmbeddingsClientOptions
{
    /// <summary>The provider's OpenAI-compatible root, without <c>/embeddings</c>: https, or http(s) on a loopback IP literal (a local server or a test's mock).</summary>
    public required Uri BaseUrl { get; init; }

    /// <summary>The provider's key, sent as <c>Authorization: Bearer</c> to <see cref="BaseUrl"/> only. Never printed.</summary>
    public required string ApiKey { get; init; }

    /// <summary>The model name the provider takes.</summary>
    public required string Model { get; init; }

    /// <summary>The vector length to ask for (<c>dimensions</c> in the request), where the model offers a choice; null: the model's own. At most <see cref="MaxDimensions"/>.</summary>
    public int? Dimensions { get; init; }

    /// <summary>
    /// How long one call may take, every batch and the reading of every answer included; null:
    /// <see cref="EmbeddingsClient.DefaultTimeout"/>. Positive and at most <see cref="EmbeddingsClient.MaxTimeout"/>. A call
    /// may pass its own.
    /// </summary>
    public TimeSpan? Timeout { get; init; }

    /// <summary>Texts per request; a longer batch is sent as several requests in turn. Null: <see cref="EmbeddingsClient.DefaultBatchSize"/> (DashScope's limit).</summary>
    public int? BatchSize { get; init; }

    /// <summary>
    /// The longest vector the client accepts; a longer one is a <see cref="EmbeddingsOutcome.ProviderError"/>
    /// (<see cref="EmbeddingsDetail.TooManyDimensions"/>), refused before it is allocated. It also bounds how much of an
    /// answer is read. Null: <see cref="EmbeddingsClient.DefaultMaxDimensions"/>.
    /// </summary>
    public int? MaxDimensions { get; init; }

    /// <summary>The clock the timeouts and a dated Retry-After run on; null: the system's.</summary>
    public TimeProvider? Clock { get; init; }

    /// <summary>What carries every request instead of the client's own transport (tests: an in-process fake; a host: another guard). The host owns it: disposing the client leaves it alone.</summary>
    public HttpMessageHandler? Transport { get; init; }

    /// <summary>What the client's own transport is wrapped in, when <see cref="Transport"/> is null: a host's own <see cref="DelegatingHandler"/>.</summary>
    public Func<HttpMessageHandler, HttpMessageHandler>? WrapTransport { get; init; }

    /// <summary>Where a call that did not answer Ok is said (one line: the outcome, its detail, the status, the latency, the count of texts and the model; never a text, a body or the key). A repeat of the same line is said once until a call answers Ok. A log that throws changes nothing.</summary>
    public Action<string>? Log { get; init; }

    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("BaseUrl = ").Append(BaseUrl).Append(", ApiKey = ***, Model = ").Append(Model)
            .Append(", Dimensions = ").Append(Dimensions).Append(", MaxDimensions = ").Append(MaxDimensions)
            .Append(", Timeout = ").Append(Timeout).Append(", BatchSize = ").Append(BatchSize);
        return true;
    }
}

/// <summary>
/// <see cref="IEmbeddingsClient"/> over the OpenAI-compatible embeddings call: <c>POST {BaseUrl}/embeddings</c> with
/// <c>{ "model", "input": [texts], "encoding_format": "float" (, "dimensions") }</c>, answered by
/// <c>{ "data": [ { "index", "embedding": [numbers] } ] }</c>. OpenAI, Qwen's compatible mode (DashScope) and most providers
/// serve it, and so do local servers. Results are outcomes (<see cref="EmbeddingsResult"/>), never exceptions for what the
/// provider or the network did; only the caller's own cancellation throws (and a call on a disposed client).
/// <list type="bullet">
/// <item><b>The key goes to the base URL only.</b> Every request goes to <c>{BaseUrl}/embeddings</c>; no redirect is
/// followed (a 3xx is <see cref="EmbeddingsOutcome.BadRequest"/>), no cookie kept. The base URL is https, or http(s) on a
/// loopback IP literal, else construction throws. A loopback base is reached without the system proxy.</item>
/// <item><b>One deadline per call</b>, shared by every batch and the reading of every answer.</item>
/// <item><b>Vectors come back unit-length</b>, in input order, all of one length, none longer than
/// <see cref="EmbeddingsClientOptions.MaxDimensions"/>; any other 2xx is <see cref="EmbeddingsOutcome.ProviderError"/>,
/// with <see cref="EmbeddingsResult.Detail"/> saying which way.</item>
/// <item><b>Answers are read bounded and as sent</b>: nothing is decompressed (none is asked for); a non-2xx is judged by
/// its status alone and its body is never read; a 2xx is read up to a cap that follows the number of texts and
/// <see cref="EmbeddingsClientOptions.MaxDimensions"/> (64 MiB at most). The provider's text is never kept.</item>
/// <item><b>Nothing is retried</b>: the caller decides when to ask again (<see cref="EmbeddingsResult.Transient"/>,
/// <see cref="EmbeddingsResult.RetryAfter"/>).</item>
/// </list>
/// One client is meant to live as long as the host (it owns its connection pool); it is safe to use from many threads.
/// </summary>
public sealed class EmbeddingsClient : IEmbeddingsClient, IDisposable
{
    /// <summary>How long one call may take by default.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);

    /// <summary>The longest timeout a client or a call takes.</summary>
    public static readonly TimeSpan MaxTimeout = TimeSpan.FromMinutes(10);

    /// <summary>The longest <see cref="EmbeddingsResult.RetryAfter"/> reported; a provider asking for longer is reported as this.</summary>
    public static readonly TimeSpan MaxRetryAfter = TimeSpan.FromHours(1);

    /// <summary>Texts per request by default: DashScope's limit, which the others take too.</summary>
    public const int DefaultBatchSize = 10;

    /// <summary>The longest vector accepted by default: above every common embedding model's (3,072 for OpenAI's largest, 4,096 for Qwen's).</summary>
    public const int DefaultMaxDimensions = 8192;

    private const long MaxAnswerBytes = 64 * 1024 * 1024;
    private const long BytesPerNumber = 32;
    private const long AnswerSlack = 64 * 1024;
    private static readonly JsonDocumentOptions Parsing = new() { AllowDuplicateProperties = false };

    private readonly HttpClient _http;
    private readonly EmbeddingsClientOptions _options;
    private readonly Uri _endpoint;
    private readonly TimeProvider _clock;
    private readonly int _maxDimensions;
    private readonly Lock _logGate = new();
    private string? _lastSaid;
    private int _disposed;

    /// <summary>A client for the provider <paramref name="options"/> names.</summary>
    /// <exception cref="ArgumentException">The base URL is neither https nor on a loopback IP literal, or carries a user (even an empty one), a query or a fragment; or the model is empty.</exception>
    /// <exception cref="ArgumentOutOfRangeException">A size is not positive, <c>Dimensions</c> is above <c>MaxDimensions</c>, or the timeout is not positive or is above <see cref="MaxTimeout"/>.</exception>
    public EmbeddingsClient(EmbeddingsClientOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (Refusal(options.BaseUrl) is { } why) throw new ArgumentException(why, nameof(options));
        if (string.IsNullOrWhiteSpace(options.Model)) throw new ArgumentException("The model is required.", nameof(options));
        if (options.Dimensions is <= 0 || options.BatchSize is <= 0 || options.MaxDimensions is <= 0)
            throw new ArgumentOutOfRangeException(nameof(options), "Dimensions, max dimensions and batch size must be positive.");
        _maxDimensions = options.MaxDimensions ?? DefaultMaxDimensions;
        if (options.Dimensions > _maxDimensions)
            throw new ArgumentOutOfRangeException(nameof(options), "Dimensions must not be above MaxDimensions.");
        if (options.Timeout is { } t && !Allowed(t))
            throw new ArgumentOutOfRangeException(nameof(options), $"The timeout must be positive and at most {MaxTimeout}.");
        _options = options;
        _clock = options.Clock ?? TimeProvider.System;
        _endpoint = new Uri(options.BaseUrl.AbsoluteUri.TrimEnd('/') + "/embeddings");
        var own = options.Transport is null;
        var transport = options.Transport ?? (options.WrapTransport ?? (h => h))(new SocketsHttpHandler
        {
            UseProxy = !LoopbackAddress.IsLoopbackIpLiteral(options.BaseUrl), // a proxy would carry the key in clear to a local http server
            AllowAutoRedirect = false,
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.None, // a compressed answer could inflate past every bound, or throw
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(1),
        });
        _http = new HttpClient(transport, disposeHandler: own) { Timeout = System.Threading.Timeout.InfiniteTimeSpan };
        _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("AgentKit.Embeddings", "1"));
    }

    /// <summary>Why a base URL is refused, or null when it is fine: https, or http(s) on a loopback IP literal; no user (an empty one included), query or fragment.</summary>
    public static string? Refusal(Uri? baseUrl)
    {
        if (baseUrl is null || !baseUrl.IsAbsoluteUri) return "The base URL must be an absolute URL.";
        if (baseUrl.Scheme is not ("https" or "http")) return "The base URL must be https.";
        if (baseUrl.Scheme == "http" && !LoopbackAddress.IsLoopbackIpLiteral(baseUrl))
            return "The base URL must be https, unless it is on a loopback IP literal (127.0.0.1 or [::1], not localhost).";
        if (baseUrl.UserInfo.Length > 0 || baseUrl.GetLeftPart(UriPartial.Authority).Contains('@', StringComparison.Ordinal)
            || baseUrl.Query.Length > 0 || baseUrl.Fragment.Length > 0)
            return "The base URL must carry no user name, query or fragment.";
        return null;
    }

    /// <summary>Releases the client's own transport (not a host's <see cref="EmbeddingsClientOptions.Transport"/>). A call after this throws <see cref="ObjectDisposedException"/>.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0) _http.Dispose();
    }

    /// <inheritdoc />
    public Task<EmbeddingsResult> EmbedOneAsync(string text, CancellationToken ct) => EmbedAsync([text], null, ct);

    /// <inheritdoc />
    public Task<EmbeddingsResult> EmbedOneAsync(string text, TimeSpan? timeout, CancellationToken ct) => EmbedAsync([text], timeout, ct);

    /// <inheritdoc />
    public Task<EmbeddingsResult> EmbedAsync(IReadOnlyList<string> texts, CancellationToken ct) => EmbedAsync(texts, null, ct);

    /// <summary>
    /// The vectors of <paramref name="texts"/>, in order: sent <c>BatchSize</c> at a time, in turn; the first batch that is not
    /// Ok is the answer for all. <paramref name="timeout"/> bounds the whole call, every batch and the reading of every
    /// answer included (null: the options', else <see cref="DefaultTimeout"/>). An empty list, or an empty or null text, is
    /// <see cref="EmbeddingsOutcome.BadRequest"/> and nothing is sent.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="timeout"/> is not positive, or is above <see cref="MaxTimeout"/>.</exception>
    /// <exception cref="ObjectDisposedException">The client was disposed.</exception>
    public async Task<EmbeddingsResult> EmbedAsync(IReadOnlyList<string> texts, TimeSpan? timeout, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(texts);
        if (timeout is { } bound && !Allowed(bound))
            throw new ArgumentOutOfRangeException(nameof(timeout), bound, $"The timeout must be positive and at most {MaxTimeout}.");
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var clock = Stopwatch.StartNew();
        if (texts.Count == 0 || texts.Any(string.IsNullOrEmpty))
            return Said(new EmbeddingsResult(EmbeddingsOutcome.BadRequest) { Detail = EmbeddingsDetail.EmptyInput }, texts.Count, clock);
        // A key no header can carry is a refused key, sent nowhere.
        var key = _options.ApiKey?.Trim();
        if (string.IsNullOrEmpty(key) || key.Any(c => c is < '!' or > '~'))
            return Said(new EmbeddingsResult(EmbeddingsOutcome.Unauthorized) { Detail = EmbeddingsDetail.UnusableKey }, texts.Count, clock);

        using var deadline = new CancellationTokenSource(timeout ?? _options.Timeout ?? DefaultTimeout, _clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        var size = _options.BatchSize ?? DefaultBatchSize;
        var all = new List<float[]>(texts.Count);
        int? status = null;
        for (var from = 0; from < texts.Count; from += size)
        {
            var one = await SendAsync(texts.Skip(from).Take(size).ToList(), key, linked.Token, ct).ConfigureAwait(false);
            if (one.Outcome != EmbeddingsOutcome.Ok) return Said(one, texts.Count, clock);
            if (all.Count > 0 && one.Vectors![0].Length != all[0].Length)
                return Said(new EmbeddingsResult(EmbeddingsOutcome.ProviderError, Status: one.Status) { Detail = EmbeddingsDetail.MixedLengths }, texts.Count, clock);
            all.AddRange(one.Vectors!);
            status = one.Status;
        }
        var asked = _options.Dimensions;
        var ignored = asked is { } d && all[0].Length != d;
        var ok = new EmbeddingsResult(EmbeddingsOutcome.Ok, [.. all], status)
        {
            RequestedDimensions = asked,
            Detail = ignored ? EmbeddingsDetail.DimensionsIgnored : null,
        };
        return ignored ? Said(ok, texts.Count, clock) : Quiet(ok);
    }

    private static bool Allowed(TimeSpan timeout) => timeout > TimeSpan.Zero && timeout <= MaxTimeout;

    /// <summary>How much of a 2xx answer is read for <paramref name="texts"/> texts: room for that many vectors of the longest length, at most 64 MiB.</summary>
    private long Cap(int texts) => Math.Min(MaxAnswerBytes, texts * _maxDimensions * BytesPerNumber + AnswerSlack);

    /// <summary>One request. Every outcome but the caller's own cancellation (and a disposed client) is a result, said by the caller.</summary>
    private async Task<EmbeddingsResult> SendAsync(List<string> texts, string key, CancellationToken token, CancellationToken ct)
    {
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

        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw; // the caller's own
        }
        catch (OperationCanceledException)
        {
            return new EmbeddingsResult(EmbeddingsOutcome.Timeout);
        }
        catch (Exception) when (!ct.IsCancellationRequested && Volatile.Read(ref _disposed) == 0)
        {
            // HttpRequestException, or whatever a host's own transport throws: the request never got an answer.
            return new EmbeddingsResult(EmbeddingsOutcome.Unreachable);
        }
        using (response)
        {
            var status = (int)response.StatusCode;
            if (status is < 200 or >= 300) return FromStatus(status, response.Headers.RetryAfter); // the body is never read
            var cap = Cap(texts.Count);
            if (response.Content.Headers.ContentLength > cap)
                return new EmbeddingsResult(EmbeddingsOutcome.ProviderError, Status: status) { Detail = EmbeddingsDetail.AnswerTooLarge };
            try
            {
                var bytes = await ReadAsync(response.Content, cap, token).ConfigureAwait(false);
                if (bytes is null) return new EmbeddingsResult(EmbeddingsOutcome.ProviderError, Status: status) { Detail = EmbeddingsDetail.AnswerTooLarge };
                var (vectors, detail) = Parse(bytes.Value, texts.Count, _maxDimensions, token);
                return vectors is null
                    ? new EmbeddingsResult(EmbeddingsOutcome.ProviderError, Status: status) { Detail = detail }
                    : new EmbeddingsResult(EmbeddingsOutcome.Ok, vectors, status);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                return new EmbeddingsResult(EmbeddingsOutcome.Timeout, Status: status);
            }
            catch (Exception e) when (!ct.IsCancellationRequested && Volatile.Read(ref _disposed) == 0)
            {
                // Broken off mid-answer, or a host transport's decompression failing (InvalidDataException and the like).
                return e is HttpRequestException or IOException
                    ? new EmbeddingsResult(EmbeddingsOutcome.Unreachable, Status: status)
                    : new EmbeddingsResult(EmbeddingsOutcome.ProviderError, Status: status) { Detail = EmbeddingsDetail.Malformed };
            }
        }
    }

    /// <summary>A non-2xx, from its status alone.</summary>
    private EmbeddingsResult FromStatus(int status, RetryConditionHeaderValue? retryAfter) => status switch
    {
        401 or 403 => new(EmbeddingsOutcome.Unauthorized, Status: status),
        429 => new(EmbeddingsOutcome.RateLimited, Status: status, RetryAfter: RetryAfter(retryAfter)),
        408 => new(EmbeddingsOutcome.Timeout, Status: status),
        503 => new(EmbeddingsOutcome.ProviderError, Status: status, RetryAfter: RetryAfter(retryAfter)),
        >= 500 => new(EmbeddingsOutcome.ProviderError, Status: status),
        _ => new(EmbeddingsOutcome.BadRequest, Status: status), // another 4xx, or a redirect never followed
    };

    /// <summary>The body, read up to <paramref name="cap"/> bytes under <paramref name="token"/>; null past it.</summary>
    private static async Task<ReadOnlyMemory<byte>?> ReadAsync(HttpContent content, long cap, CancellationToken token)
    {
        var stream = await content.ReadAsStreamAsync(token).ConfigureAwait(false);
        await using (stream.ConfigureAwait(false))
        {
            using var into = new MemoryStream();
            var chunk = new byte[16 * 1024];
            int n;
            while ((n = await stream.ReadAsync(chunk, token).ConfigureAwait(false)) > 0)
            {
                if (into.Length + n > cap) return null;
                into.Write(chunk, 0, n);
            }
            return into.GetBuffer().AsMemory(0, (int)into.Length);
        }
    }

    private TimeSpan? RetryAfter(RetryConditionHeaderValue? header)
    {
        TimeSpan? wait = header?.Delta is { } delta ? delta
            : header?.Date is { } date ? date - _clock.GetUtcNow()
            : null;
        return wait > TimeSpan.Zero ? (wait > MaxRetryAfter ? MaxRetryAfter : wait) : null;
    }

    /// <summary>
    /// The vectors of an answer, in input order and normalised, or null and the <see cref="EmbeddingsDetail"/> token that
    /// says why. A vector longer than <paramref name="maxDimensions"/> is refused before it is allocated; the work stops
    /// when <paramref name="token"/> is cancelled.
    /// </summary>
    internal static (float[][]? Vectors, string? Detail) Parse(ReadOnlyMemory<byte> bytes, int count, int maxDimensions, CancellationToken token)
    {
        try
        {
            using var doc = JsonDocument.Parse(bytes, Parsing);
            if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("data", out var data)
                || data.ValueKind != JsonValueKind.Array) return (null, EmbeddingsDetail.Malformed);
            if (data.GetArrayLength() != count) return (null, EmbeddingsDetail.WrongCount);
            var vectors = new float[count][];
            var i = 0;
            foreach (var entry in data.EnumerateArray())
            {
                token.ThrowIfCancellationRequested();
                if (entry.ValueKind != JsonValueKind.Object) return (null, EmbeddingsDetail.Malformed);
                var index = i++;
                if (entry.TryGetProperty("index", out var ix) && !(ix.ValueKind == JsonValueKind.Number && ix.TryGetInt32(out index)))
                    return (null, EmbeddingsDetail.BadIndex);
                if (index < 0 || index >= count || vectors[index] is not null) return (null, EmbeddingsDetail.BadIndex);
                if (!entry.TryGetProperty("embedding", out var numbers) || numbers.ValueKind != JsonValueKind.Array) return (null, EmbeddingsDetail.Malformed);
                var length = numbers.GetArrayLength();
                if (length == 0) return (null, EmbeddingsDetail.Malformed);
                if (length > maxDimensions) return (null, EmbeddingsDetail.TooManyDimensions);
                var v = new float[length];
                var j = 0;
                foreach (var x in numbers.EnumerateArray())
                {
                    if (x.ValueKind != JsonValueKind.Number) return (null, EmbeddingsDetail.Malformed);
                    if (!x.TryGetDouble(out var value) || !float.IsFinite((float)value)) return (null, EmbeddingsDetail.NotFinite);
                    v[j++] = (float)value;
                }
                if (EmbeddingVectors.Normalised(v) is not { } unit) return (null, EmbeddingsDetail.ZeroVector);
                vectors[index] = unit;
            }
            return vectors.All(v => v.Length == vectors[0].Length) ? (vectors, null) : (null, EmbeddingsDetail.MixedLengths);
        }
        catch (JsonException)
        {
            return (null, EmbeddingsDetail.Malformed);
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
        var what = $"{result.Reason}{(result.Detail is { } d ? $" {d}" : "")}{(result.Status is { } s ? $" (HTTP {s})" : "")}";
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
