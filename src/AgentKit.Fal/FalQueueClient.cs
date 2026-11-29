using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AgentKit.Fal;

/// <summary>How a <see cref="FalQueueClient"/> is made. Every property may be left out.</summary>
public sealed record FalQueueClientOptions
{
    /// <summary>The mock's address (http(s) on a loopback IP literal, <see cref="LoopbackAddress"/>), or null for fal itself. Anything else is refused at construction.</summary>
    public Uri? LoopbackOverride { get; init; }

    /// <summary>
    /// What carries every request instead of the client's own transports (tests: an in-process fake). With it, reads and
    /// submits share it, so the submit's own-connection rule is the transport's to keep.
    /// </summary>
    public HttpMessageHandler? Transport { get; init; }

    /// <summary>
    /// What the client's OWN transports are wrapped in, when <see cref="Transport"/> is null: a host's egress guard, a
    /// test's loopback-only check. Each of the two transports (reads, submits) is wrapped once.
    /// </summary>
    public Func<HttpMessageHandler, HttpMessageHandler>? WrapTransport { get; init; }

    /// <summary>Where a call that did not answer Ok is said (one line, never a prompt, a body or a key). A log that throws changes nothing.</summary>
    public Action<string>? Log { get; init; }

    /// <summary>How long one call may take before it is given up (a submit given up is Ambiguous); null: <see cref="FalQueueClient.DefaultTimeout"/>.</summary>
    public TimeSpan? Timeout { get; init; }
}

/// <summary>
/// <see cref="IFalQueueClient"/> over fal's queue (<c>https://queue.fal.run</c>). Lifted from Echo of Dreams'
/// <c>FalQueueClient</c> and the vision studio's, which shared this design.
/// <list type="bullet">
/// <item><b>Submit</b> is <c>POST {queue}/{endpoint}</c>; <b>status</b>, <b>result</b> and <b>cancel</b> use the owner/app
/// path computed from the endpoint (<c>{owner}/{app}/requests/{id}…</c>; fal answers 405 on the full endpoint path
/// there), never the addresses fal answered, so no address a provider supplied ever receives the key.</item>
/// <item><b>The base address is fixed</b> (<see cref="FalQueue"/>). The only override is a loopback IP literal
/// (<see cref="LoopbackAddress"/>): a local mock. Any other override is refused at construction: there is then no
/// client, never a fallback to fal.</item>
/// <item><b>Outcomes, never exceptions</b> for what fal or the network did; only the caller's own cancellation throws.
/// A submit whose fate is unknown is <see cref="FalCallOutcome.Ambiguous"/>. A read (status, result, cancel) that fails
/// is <see cref="FalCallOutcome.Transient"/>: it can be asked again.</item>
/// <item><b>A submit never rides a pooled connection</b>, nor leaves one: a connection the server closed while idle is one
/// the transport may silently send the request again on, and a submit sent twice may be paid twice.</item>
/// <item><b>fal's text is never kept</b>: only its <c>error_type</c> (or <c>detail[n].type</c>, or the
/// <c>X-Fal-Error-Type</c> header) when it is a plain identifier.</item>
/// <item><b>No redirect is followed</b>, no cookie kept, an answer is read up to 4 MiB. A key that is empty, or holds
/// anything but printable ASCII (a line break, a NUL, a tab), is answered Unauthorized and sent nowhere.</item>
/// <item><b>Logs</b>: a line for a call that did not answer Ok, with the step, the endpoint, the status, the latency and
/// the request id (a read failing the same way again for the same request is said once); never a prompt, a body or a key.</item>
/// </list>
/// The client never re-sends anything and never sets <c>X-Fal-No-Retry</c>, <c>X-Fal-Store-IO</c> or <c>sync_mode</c>:
/// fal retries on its own side, and a result stays fetchable for its usual time. One client is meant to live as long as
/// the host (it owns its connection pools).
/// </summary>
public sealed class FalQueueClient : IFalQueueClient, IDisposable
{
    /// <summary>fal's queue: the only address the client sends to, but for a loopback mock.</summary>
    public static readonly Uri FalQueue = new("https://queue.fal.run/");

    /// <summary>How long one call may take by default.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);

    /// <summary>The error type the client itself answers for an endpoint that is no fal endpoint (nothing is sent).</summary>
    public const string InvalidEndpoint = "invalid_endpoint";

    /// <summary>The header that carries <see cref="FalSubmitOptions.StartTimeoutSeconds"/>.</summary>
    public const string StartTimeoutHeader = "X-Fal-Request-Start-Timeout";

    private const int MaxAnswerBytes = 4 * 1024 * 1024;

    /// <summary>
    /// How fal's answers are parsed: a property given twice is a JsonException (an answer that can't be read), never a
    /// lazy JsonObject that throws ArgumentException later, after a submit was taken.
    /// </summary>
    internal static readonly JsonDocumentOptions Parsing = new() { AllowDuplicateProperties = false };

    /// <summary>How many requests' last failure line is remembered for the once-only rule before it starts over.</summary>
    private const int MaxRemembered = 1024;
    private readonly HttpClient _reads, _submits;
    private readonly Action<string>? _log;
    private readonly Dictionary<string, (string Said, LinkedListNode<string> Node)> _said = new(StringComparer.Ordinal);
    private readonly LinkedList<string> _saidOrder = new();
    private readonly Lock _saidGate = new();

    /// <summary>A client for fal's queue (or the loopback mock <paramref name="options"/> names).</summary>
    /// <exception cref="ArgumentException">The override is not an http(s) address on a loopback IP literal.</exception>
    public FalQueueClient(FalQueueClientOptions? options = null)
    {
        options ??= new FalQueueClientOptions();
        if (options.LoopbackOverride is null) QueueBase = FalQueue;
        else if (LoopbackAddress.TryParse(options.LoopbackOverride.OriginalString, out var mock)) QueueBase = mock;
        else throw new ArgumentException($"fal's address can only be moved to a loopback mock: {LoopbackAddress.Rule}", nameof(options));
        _log = options.Log;
        var wrap = options.WrapTransport ?? (h => h);
        var timeout = options.Timeout ?? DefaultTimeout;
        var own = options.Transport is null;
        // A mock is on this machine: no proxy, which would carry the key in clear over http to wherever it sits.
        var useProxy = options.LoopbackOverride is null;
        _reads = new HttpClient(options.Transport ?? wrap(NewTransport(pooled: true, useProxy)), disposeHandler: own) { Timeout = timeout, MaxResponseContentBufferSize = MaxAnswerBytes };
        _submits = new HttpClient(options.Transport ?? wrap(NewTransport(pooled: false, useProxy)), disposeHandler: own) { Timeout = timeout, MaxResponseContentBufferSize = MaxAnswerBytes };
    }

    /// <summary>Where every request goes: fal's queue, or the loopback mock.</summary>
    public Uri QueueBase { get; }

    /// <summary>
    /// The client's own transport: no redirects followed, no cookies, no decompression, connections renewed every few
    /// minutes (or never reused); the system proxy only for fal itself, never for a loopback mock.
    /// </summary>
    internal static SocketsHttpHandler NewTransport(bool pooled = true, bool useProxy = true) => new()
    {
        UseProxy = useProxy,
        AllowAutoRedirect = false,
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.None,
        PooledConnectionLifetime = pooled ? TimeSpan.FromMinutes(5) : TimeSpan.Zero,
        PooledConnectionIdleTimeout = pooled ? TimeSpan.FromMinutes(1) : TimeSpan.Zero,
    };

    /// <inheritdoc />
    public void Dispose()
    {
        _reads.Dispose();
        _submits.Dispose();
    }

    // --- the four calls ---

    /// <inheritdoc />
    public Task<FalCall<FalSubmitted>> SubmitAsync(string apiKey, string endpoint, JsonObject input, CancellationToken ct) =>
        SubmitAsync(apiKey, endpoint, input, FalSubmitOptions.None, ct);

    /// <inheritdoc />
    public Task<FalCall<FalSubmitted>> SubmitAsync(string apiKey, string endpoint, JsonObject input, FalSubmitOptions? options, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!TryPaths(endpoint, out var full, out _)) return Task.FromResult(Invalid<FalSubmitted>("submit", endpoint, null));
        int? startTimeout = options?.StartTimeoutSeconds is > 0 and var seconds ? seconds : null;
        return SendAsync(apiKey, () =>
        {
            var post = new HttpRequestMessage(HttpMethod.Post, new Uri(QueueBase, full)) { Content = new StringContent(input.ToJsonString(), Encoding.UTF8, "application/json") };
            post.Headers.ConnectionClose = true; // its connection is its own (see the class)
            if (startTimeout is { } s) post.Headers.TryAddWithoutValidation(StartTimeoutHeader, s.ToString(CultureInfo.InvariantCulture));
            return post;
        }, endpoint, "submit", null, idempotent: false, (code, body) =>
        {
            var root = JsonNode.Parse(body, documentOptions: Parsing) as JsonObject;
            return root?["request_id"] is JsonValue id && id.TryGetValue<string>(out var text) && IsRequestId(text)
                ? (true, new FalSubmitted(text, AddressOf(root["status_url"]), AddressOf(root["response_url"]), AddressOf(root["cancel_url"])))
                : (false, null!);
        }, ct);
    }

    /// <inheritdoc />
    public Task<FalCall<FalJobState>> GetStatusAsync(string apiKey, string endpoint, string requestId, CancellationToken ct)
    {
        if (!TryPaths(endpoint, out _, out var app)) return Task.FromResult(Invalid<FalJobState>("status", endpoint, requestId));
        if (!IsRequestId(requestId)) return Task.FromResult(NoSuchRequest(new FalCall<FalJobState>(FalCallOutcome.NotFound), "status", endpoint, requestId));
        return SendAsync(apiKey, () => new HttpRequestMessage(HttpMethod.Get, new Uri(QueueBase, $"{app}/requests/{Uri.EscapeDataString(requestId)}/status")),
            endpoint, "status", requestId, idempotent: true, (code, body) =>
            {
                if (JsonNode.Parse(body, documentOptions: Parsing) is not JsonObject root) return (false, null!);
                FalJobPhase? phase = TextOf(root["status"]) switch
                {
                    "IN_QUEUE" => FalJobPhase.InQueue,
                    "IN_PROGRESS" => FalJobPhase.InProgress,
                    "COMPLETED" => FalJobPhase.Completed,
                    _ => null,
                };
                if (phase is null) return (false, null!);
                // fal has no failed status: a completed request that failed carries an error.
                var failed = phase == FalJobPhase.Completed && root["error"] is not null;
                int? position = phase == FalJobPhase.InQueue && root["queue_position"] is JsonValue p && p.TryGetValue<int>(out var at) && at >= 0 ? at : null;
                return (true, new FalJobState(phase.Value, failed, failed ? Identifier(root["error_type"]) : null, position));
            }, ct);
    }

    /// <inheritdoc />
    public Task<FalCall<FalResult>> GetResultAsync(string apiKey, string endpoint, string requestId, CancellationToken ct)
    {
        if (!TryPaths(endpoint, out _, out var app)) return Task.FromResult(Invalid<FalResult>("result", endpoint, requestId));
        if (!IsRequestId(requestId)) return Task.FromResult(NoSuchRequest(new FalCall<FalResult>(FalCallOutcome.NotFound), "result", endpoint, requestId));
        return SendAsync(apiKey, () => new HttpRequestMessage(HttpMethod.Get, new Uri(QueueBase, $"{app}/requests/{Uri.EscapeDataString(requestId)}")),
            endpoint, "result", requestId, idempotent: true, (code, body) => JsonNode.Parse(body, documentOptions: Parsing) is JsonObject root ? (true, new FalResult(root)) : (false, null!), ct);
    }

    /// <inheritdoc />
    public Task<FalCall<FalCancel>> CancelAsync(string apiKey, string endpoint, string requestId, CancellationToken ct)
    {
        if (!TryPaths(endpoint, out _, out var app)) return Task.FromResult(Invalid<FalCancel>("cancel", endpoint, requestId));
        if (!IsRequestId(requestId)) return Task.FromResult(NoSuchRequest(new FalCall<FalCancel>(FalCallOutcome.Ok, FalCancel.NotFound), "cancel", endpoint, requestId));
        return SendAsync(apiKey, () => new HttpRequestMessage(HttpMethod.Put, new Uri(QueueBase, $"{app}/requests/{Uri.EscapeDataString(requestId)}/cancel")),
            endpoint, "cancel", requestId, idempotent: true, (code, _) => code switch
            {
                200 => (true, FalCancel.Removed),
                202 => (true, FalCancel.Requested),
                _ => (false, default),
            }, ct, cancelAnswers: true);
    }

    // --- one exchange ---

    private async Task<FalCall<T>> SendAsync<T>(string apiKey, Func<HttpRequestMessage> make, string endpoint, string step, string? requestId, bool idempotent,
        Func<int, string, (bool Ok, T Value)> parse, CancellationToken ct, bool cancelAnswers = false)
    {
        // A key no header can carry is a refused key, sent nowhere.
        if (!IsSendableKey(apiKey))
        {
            Say(step, endpoint, requestId, "the key can't be sent in a header, sent nowhere", Stopwatch.StartNew(), FalCallOutcome.Unauthorized);
            return new FalCall<T>(FalCallOutcome.Unauthorized);
        }
        using var request = make();
        request.Headers.Authorization = new AuthenticationHeaderValue("Key", apiKey.Trim());
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        var clock = Stopwatch.StartNew();
        HttpResponseMessage response;
        try
        {
            response = await (idempotent ? _reads : _submits).SendAsync(request, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw; // the caller's own
        }
        catch (TaskCanceledException)
        {
            // The timeout: the request was (or may have been) sent and no answer came.
            var outcome = idempotent ? FalCallOutcome.Transient : FalCallOutcome.Ambiguous;
            Say(step, endpoint, requestId, "no answer", clock, outcome);
            return new FalCall<T>(outcome);
        }
        catch (HttpRequestException e)
        {
            // Only a failure before the request left proves fal never saw it; anything later may have queued a submit.
            var outcome = idempotent || NeverSent(e) ? FalCallOutcome.Transient : FalCallOutcome.Ambiguous;
            Say(step, endpoint, requestId, $"the exchange failed ({e.HttpRequestError})", clock, outcome);
            return new FalCall<T>(outcome);
        }

        using (response)
        {
            var code = (int)response.StatusCode;
            string body;
            try
            {
                // As bytes, decoded as UTF-8 (RFC 8259: JSON exchanged between systems is UTF-8), never by the charset the
                // answer names: an unknown one (charset=bogus) made ReadAsStringAsync throw InvalidOperationException
                // past every catch here, out of a submit fal had taken.
                body = Utf8(await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception e) when (e is HttpRequestException or IOException or TaskCanceledException)
            {
                // The answer broke off after fal began it: a submit may well have been queued.
                var outcome = idempotent ? FalCallOutcome.Transient : FalCallOutcome.Ambiguous;
                Say(step, endpoint, requestId, $"http {code}, the answer broke off", clock, outcome);
                return new FalCall<T>(outcome, default, code);
            }

            if (cancelAnswers && code is 400 or 404)
                return new FalCall<T>(FalCallOutcome.Ok, (T)(object)(code == 400 ? FalCancel.AlreadyCompleted : FalCancel.NotFound), code);

            if (code is < 200 or > 299)
            {
                var outcome = code switch
                {
                    401 or 403 => FalCallOutcome.Unauthorized,
                    404 => FalCallOutcome.NotFound,
                    // Asked to slow down, or a gateway that never reached fal (502, 503): nothing was queued.
                    429 or 502 or 503 => FalCallOutcome.Transient,
                    // Any other 5xx (500, 504, …) or a 408 may have come after fal took a submit.
                    408 or >= 500 when !idempotent => FalCallOutcome.Ambiguous,
                    408 or >= 500 => FalCallOutcome.Transient,
                    // 3xx (never followed) and 4xx: the request is refused as it is. A result is read only after the
                    // status says COMPLETED, so a 4xx there is the request's own failure.
                    _ => FalCallOutcome.Refused,
                };
                var errorType = ErrorTypeOf(body) ?? (response.Headers.TryGetValues("X-Fal-Error-Type", out var named) ? Identifier(named.FirstOrDefault()) : null);
                Say(step, endpoint, requestId, $"http {code}{(errorType is null ? "" : $" ({errorType})")}", clock, outcome);
                return new FalCall<T>(outcome, default, code, errorType);
            }

            // A 2xx that cannot be read: for a read, ask again; for a submit, fal took something that cannot be named.
            var unreadable = idempotent ? FalCallOutcome.Transient : FalCallOutcome.Ambiguous;
            (bool Ok, T Value) read;
            try { read = parse(code, body); }
            catch (JsonException) { read = (false, default!); }
            catch (ArgumentException) { read = (false, default!); } // a lazy JsonObject's duplicate key, should Parsing ever allow one
            if (!read.Ok)
            {
                Say(step, endpoint, requestId, $"http {code}, an answer that cannot be read", clock, unreadable);
                return new FalCall<T>(unreadable, default, code);
            }
            if (requestId is not null) Forget($"{step} {requestId}"); // a later failure is said again
            return new FalCall<T>(FalCallOutcome.Ok, read.Value, code);
        }
    }

    /// <summary>
    /// A line for a call that did not answer Ok. A read that fails the same way as the last time for that request (fal
    /// unreachable, looked at every few seconds) is said once, until it answers Ok again. What makes two lines the same
    /// call is the request by default; a refusal before sending names its own repeat key (the endpoint, or the endpoint
    /// and the id). With no key, every line is said.
    /// </summary>
    private void Say(string step, string endpoint, string? requestId, string what, Stopwatch clock, FalCallOutcome outcome, string? repeatKey = null)
    {
        if (_log is null) return;
        var key = repeatKey ?? (requestId is null ? null : $"{step} {requestId}");
        if (key is not null && !Remember(key, $"{what} {outcome}")) return;
        try
        {
            _log($"fal {step} {endpoint}{(requestId is null ? "" : $" request {requestId}")}: {what} in {clock.ElapsedMilliseconds.ToString(CultureInfo.InvariantCulture)} ms, taken as {outcome}");
        }
#pragma warning disable CA1031 // a log that cannot be written changes nothing
        catch (Exception) { }
#pragma warning restore CA1031
    }

    /// <summary>
    /// Whether <paramref name="said"/> is new for <paramref name="key"/> (then it is remembered). The memory keeps the
    /// <see cref="MaxRemembered"/> keys used last (a repeat counts as a use) and lets the least recent go, so a host
    /// polling a set of failing requests that fits says each once, and a long-running one doesn't keep every request it
    /// ever looked at. A host cycling through more failing requests than that, in turn, says every poll: each key has
    /// been let go before it comes round again.
    /// </summary>
    private bool Remember(string key, string said)
    {
        lock (_saidGate)
        {
            if (_said.TryGetValue(key, out var last))
            {
                _saidOrder.Remove(last.Node);
                if (last.Said == said)
                {
                    _said[key] = (said, _saidOrder.AddLast(last.Node.Value));
                    return false;
                }
            }
            else if (_said.Count >= MaxRemembered && _saidOrder.First is { } oldest)
            {
                _said.Remove(oldest.Value);
                _saidOrder.RemoveFirst();
            }
            _said[key] = (said, _saidOrder.AddLast(key));
            return true;
        }
    }

    private void Forget(string key)
    {
        lock (_saidGate)
        {
            if (_said.Remove(key, out var last)) _saidOrder.Remove(last.Node);
        }
    }

    /// <summary>JSON's bytes as text: UTF-8, a leading byte-order mark dropped; a byte that isn't UTF-8 reads as U+FFFD.</summary>
    internal static string Utf8(byte[] bytes) =>
        bytes.AsSpan().StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]) ? Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3) : Encoding.UTF8.GetString(bytes);

    private FalCall<T> Invalid<T>(string step, string endpoint, string? requestId)
    {
        // The line never repeats what was refused: neither the endpoint nor the request id (checked after the endpoint,
        // so it can be anything, a line break included). The memory keys on a digest of both, so a poll that keeps asking
        // says it once and a long id costs no memory. With no log there is nothing to say, so nothing is hashed.
        if (_log is not null)
            Say(step, "(not a fal endpoint)", null, "nothing sent", Stopwatch.StartNew(), FalCallOutcome.Refused,
                repeatKey: RepeatKey(step, "endpoint", endpoint, requestId));
        return new(FalCallOutcome.Refused, default, null, InvalidEndpoint);
    }

    private FalCall<T> NoSuchRequest<T>(FalCall<T> answer, string step, string endpoint, string requestId)
    {
        // The endpoint passed TryPaths (plain segments); the id did not pass and is never said.
        if (_log is not null)
            Say(step, endpoint, null, "a request id that can't be fal's, nothing sent", Stopwatch.StartNew(), answer.Outcome,
                repeatKey: RepeatKey(step, "id", endpoint, requestId));
        return answer;
    }

    /// <summary>A bounded repeat key for what was refused: the step, the kind, and a SHA-256 of the refused text.</summary>
    internal static string RepeatKey(string step, string kind, string? endpoint, string? requestId)
    {
        var digest = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes($"{endpoint}\n{requestId}"));
        return $"{step} {kind} {Convert.ToHexStringLower(digest)}";
    }

    /// <summary>The repeat keys remembered now (tests: the memory's bound and what it holds).</summary>
    internal IReadOnlyList<string> RememberedKeys()
    {
        lock (_saidGate) return [.. _saidOrder];
    }

    // --- pure pieces (tested on their own) ---

    /// <summary>A failure before the request was sent: the connection, its name or its TLS never came up.</summary>
    internal static bool NeverSent(HttpRequestException e) =>
        e.HttpRequestError is HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError or HttpRequestError.SecureConnectionError;

    /// <summary>The submit path: the whole endpoint (<c>fal-ai/nano-banana/edit</c>), each segment escaped. Throws for what is no endpoint.</summary>
    internal static string ModelPath(string endpoint) => string.Join('/', Segments(endpoint).Select(Uri.EscapeDataString));

    /// <summary>The status, result and cancel path: owner and app only, the first two segments (<c>fal-ai/nano-banana</c>). Throws for what is no endpoint.</summary>
    internal static string AppPath(string endpoint) => string.Join('/', Segments(endpoint).Take(2).Select(Uri.EscapeDataString));

    private static bool TryPaths(string endpoint, out string full, out string app)
    {
        try { (full, app) = (ModelPath(endpoint), AppPath(endpoint)); return true; }
        catch (ArgumentException) { (full, app) = ("", ""); return false; }
    }

    /// <summary>The longest endpoint taken; fal's run to a few dozen characters, and a non-Ok line names the endpoint.</summary>
    internal const int MaxEndpoint = 256;

    private static string[] Segments(string endpoint)
    {
        if (endpoint is null || endpoint.Length > MaxEndpoint)
            throw new ArgumentException($"a fal endpoint is owner/app[/path], at most {MaxEndpoint} characters", nameof(endpoint));
        var segments = endpoint.Split('/');
        if (segments.Length < 2 || segments.Any(s => s.Length == 0 || s is "." or ".." || !IsPlainToken(s)))
            throw new ArgumentException("a fal endpoint is owner/app[/path], plain segments only", nameof(endpoint));
        return segments;
    }

    private static bool IsRequestId(string? id) => id is { Length: > 0 and <= 200 } && IsPlainToken(id);

    private static bool IsPlainToken(string text) => text.Length > 0 && text.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    /// <summary>A key a header can carry: not empty, and printable ASCII only (no line break, NUL, tab or other control character).</summary>
    internal static bool IsSendableKey(string? key) => key?.Trim() is { Length: > 0 } trimmed && trimmed.All(c => c is > ' ' and < '\u007f');

    /// <summary>fal's machine-readable error type from an error body: <c>error_type</c>, else the first <c>detail[n].type</c>; never a message.</summary>
    internal static string? ErrorTypeOf(string body)
    {
        try
        {
            if (JsonNode.Parse(body, documentOptions: Parsing) is not JsonObject root) return null;
            if (Identifier(root["error_type"]) is { } type) return type;
            if (root["detail"] is JsonArray detail)
                foreach (var item in detail)
                    if (item is JsonObject o && Identifier(o["type"]) is { } t) return t;
            return null;
        }
        catch (JsonException) { return null; }
        catch (ArgumentException) { return null; }
    }

    private static string? Identifier(JsonNode? node) => Identifier(TextOf(node));

    private static string? Identifier(string? text) => text is { Length: > 0 and <= 64 } && text.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.') ? text : null;

    private static string? TextOf(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var text) ? text : null;

    /// <summary>An address fal answered, kept only when it is an absolute http(s) address with no user name in it (it is stored, never called).</summary>
    private static string? AddressOf(JsonNode? node) =>
        TextOf(node) is { Length: > 0 and <= 2048 } text && Uri.TryCreate(text, UriKind.Absolute, out var uri)
        && uri.Scheme is "https" or "http" && uri.UserInfo.Length == 0 ? uri.AbsoluteUri : null;
}
