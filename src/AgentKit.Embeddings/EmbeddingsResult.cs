namespace AgentKit.Embeddings;

/// <summary>What a call came to. Only <see cref="Ok"/> carries vectors; none of the others is an answer about the text.</summary>
public enum EmbeddingsOutcome
{
    /// <summary>One unit-length vector per text, in input order.</summary>
    Ok,
    /// <summary>No answer within the call's timeout (one deadline for the whole call, every batch included), or a 408. Ask again later.</summary>
    Timeout,
    /// <summary>429: too many requests. Ask again later, after <see cref="EmbeddingsResult.RetryAfter"/> when the provider said.</summary>
    RateLimited,
    /// <summary>401 or 403, or a key no header can carry (then sent nowhere). Nothing works until the key is fixed.</summary>
    Unauthorized,
    /// <summary>Another 4xx (a wrong model name, a wrong path), a redirect (never followed), or nothing to embed: fix the request or the configuration.</summary>
    BadRequest,
    /// <summary>A 5xx, or a 2xx that is not one finite, non-zero vector per text of one length within the limits (<see cref="EmbeddingsResult.Detail"/> says which): the provider's fault. Ask again later.</summary>
    ProviderError,
    /// <summary>The connection failed: name resolution, refused, TLS, broken off. Ask again later.</summary>
    Unreachable,
}

/// <summary>
/// The result of one call: an outcome, and with <see cref="EmbeddingsOutcome.Ok"/> the vectors. Never the provider's
/// text, never the key.
/// </summary>
/// <param name="Outcome">What the call came to.</param>
/// <param name="Vectors">With Ok: one unit-length vector per input text, in input order, all of one length. Otherwise null.</param>
/// <param name="Status">The HTTP status, when the provider answered (with Ok: the last batch's).</param>
/// <param name="RetryAfter">With a 429 (RateLimited) or a 503 (ProviderError): the provider's Retry-After, when it sent one as a delay or a date, at most <see cref="EmbeddingsClient.MaxRetryAfter"/>.</param>
public sealed record EmbeddingsResult(EmbeddingsOutcome Outcome, float[][]? Vectors = null, int? Status = null, TimeSpan? RetryAfter = null)
{
    /// <summary>Whether asking again later can succeed with the same configuration.</summary>
    public bool Transient => Outcome is EmbeddingsOutcome.Timeout or EmbeddingsOutcome.RateLimited or EmbeddingsOutcome.ProviderError
        or EmbeddingsOutcome.Unreachable;

    /// <summary>The outcome as a snake_case reason (<c>rate_limited</c>, <c>unauthorized</c>, …), for a status line or a log.</summary>
    public string Reason => Outcome switch
    {
        EmbeddingsOutcome.Ok => "ok",
        EmbeddingsOutcome.Timeout => "timeout",
        EmbeddingsOutcome.RateLimited => "rate_limited",
        EmbeddingsOutcome.Unauthorized => "unauthorized",
        EmbeddingsOutcome.BadRequest => "bad_request",
        EmbeddingsOutcome.ProviderError => "provider_error",
        _ => "unreachable",
    };

    /// <summary>
    /// Why, in one fixed token from <see cref="EmbeddingsDetail"/>, when the outcome alone doesn't say: which way an answer
    /// was unreadable, or (with <see cref="EmbeddingsOutcome.Ok"/>) that the provider ignored the dimensions asked for.
    /// Never the provider's text. Null otherwise.
    /// </summary>
    public string? Detail { get; init; }

    /// <summary>
    /// With <see cref="EmbeddingsOutcome.Ok"/>: the <c>dimensions</c> the request asked for (the options'
    /// <see cref="EmbeddingsClientOptions.Dimensions"/>), or null when it asked for none. The vectors are as they came, so a
    /// provider that ignored the request shows here: compare with <c>Vectors[0].Length</c> (and
    /// <see cref="EmbeddingsDetail.DimensionsIgnored"/> in <see cref="Detail"/>).
    /// </summary>
    public int? RequestedDimensions { get; init; }
}

/// <summary>The fixed tokens <see cref="EmbeddingsResult.Detail"/> holds. New ones may be added; none is ever the provider's text.</summary>
public static class EmbeddingsDetail
{
    /// <summary>A 2xx that is not the embeddings shape: not JSON (a byte order mark, a compressed body, a property given twice), no <c>data</c> array, an entry without an <c>embedding</c> array of numbers, or an empty one.</summary>
    public const string Malformed = "malformed";

    /// <summary>A 2xx with a number of vectors other than the number of texts sent.</summary>
    public const string WrongCount = "wrong_count";

    /// <summary>An <c>index</c> that is not an integer, is out of range, or repeats another.</summary>
    public const string BadIndex = "bad_index";

    /// <summary>A number that is not finite as a 32-bit float (an overflow such as <c>1e300</c>).</summary>
    public const string NotFinite = "not_finite";

    /// <summary>A vector with no length (all zeros, or numbers too small for a 32-bit float).</summary>
    public const string ZeroVector = "zero_vector";

    /// <summary>Vectors of two lengths, in one answer or across the batches of one call.</summary>
    public const string MixedLengths = "mixed_lengths";

    /// <summary>A vector longer than <see cref="EmbeddingsClientOptions.MaxDimensions"/>, refused before it is allocated.</summary>
    public const string TooManyDimensions = "too_many_dimensions";

    /// <summary>A 2xx body longer than the client reads for that many texts; refused before it is parsed.</summary>
    public const string AnswerTooLarge = "answer_too_large";

    /// <summary>With Ok: the vectors' length is not the <c>dimensions</c> asked for (see <see cref="EmbeddingsResult.RequestedDimensions"/>).</summary>
    public const string DimensionsIgnored = "dimensions_ignored";

    /// <summary>With BadRequest: an empty list, or an empty or null text; nothing was sent.</summary>
    public const string EmptyInput = "empty_input";

    /// <summary>With Unauthorized: a key no header can carry (empty, or anything but printable ASCII without spaces); nothing was sent.</summary>
    public const string UnusableKey = "unusable_key";
}

/// <summary>
/// The embeddings call: texts in, one unit-length vector per text out, or an outcome that says why not. Every call answers
/// an <see cref="EmbeddingsResult"/>; only the caller's own cancellation throws.
/// </summary>
public interface IEmbeddingsClient
{
    /// <summary>
    /// The vectors of <paramref name="texts"/>, in order. <paramref name="timeout"/> bounds the whole call, every batch
    /// and the reading of every answer included (null: the client's own).
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="timeout"/> is not positive, or is above <see cref="EmbeddingsClient.MaxTimeout"/>.</exception>
    /// <exception cref="ObjectDisposedException">The client was disposed.</exception>
    Task<EmbeddingsResult> EmbedAsync(IReadOnlyList<string> texts, TimeSpan? timeout, CancellationToken ct);

    /// <summary>The vectors of <paramref name="texts"/>, in order, within the client's own timeout.</summary>
    Task<EmbeddingsResult> EmbedAsync(IReadOnlyList<string> texts, CancellationToken ct) => EmbedAsync(texts, null, ct);

    /// <summary>The vector of one text, within <paramref name="timeout"/> (null: the client's own).</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="timeout"/> is not positive, or is above <see cref="EmbeddingsClient.MaxTimeout"/>.</exception>
    /// <exception cref="ObjectDisposedException">The client was disposed.</exception>
    Task<EmbeddingsResult> EmbedOneAsync(string text, TimeSpan? timeout, CancellationToken ct) => EmbedAsync([text], timeout, ct);

    /// <summary>The vector of one text, within the client's own timeout.</summary>
    Task<EmbeddingsResult> EmbedOneAsync(string text, CancellationToken ct) => EmbedOneAsync(text, null, ct);
}
