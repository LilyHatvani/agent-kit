namespace AgentKit.Embeddings;

/// <summary>What a call came to. Only <see cref="Ok"/> carries vectors; none of the others is an answer about the text.</summary>
public enum EmbeddingsOutcome
{
    /// <summary>One unit-length vector per text, in input order.</summary>
    Ok,
    /// <summary>No answer within the call's timeout. Ask again later.</summary>
    Timeout,
    /// <summary>429: too many requests. Ask again later, after <see cref="EmbeddingsResult.RetryAfter"/> when the provider said.</summary>
    RateLimited,
    /// <summary>401 or 403, or a key no header can carry (then sent nowhere). Nothing works until the key is fixed.</summary>
    Unauthorized,
    /// <summary>Another 4xx (a wrong model name, a wrong path), a redirect (never followed), or nothing to embed: fix the request or the configuration.</summary>
    BadRequest,
    /// <summary>A 5xx, or a 2xx that is not one vector per text of one length: the provider's fault. Ask again later.</summary>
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
/// <param name="Status">The HTTP status, when the provider answered.</param>
/// <param name="RetryAfter">With RateLimited: the provider's Retry-After, when it sent one as a delay or a date.</param>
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
}

/// <summary>
/// The embeddings call: texts in, one unit-length vector per text out, or an outcome that says why not. Every call answers
/// an <see cref="EmbeddingsResult"/>; only the caller's own cancellation throws.
/// </summary>
public interface IEmbeddingsClient
{
    /// <summary>
    /// The vectors of <paramref name="texts"/>, in order. <paramref name="timeout"/> bounds each request (null: the
    /// client's own).
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="timeout"/> is not positive.</exception>
    Task<EmbeddingsResult> EmbedAsync(IReadOnlyList<string> texts, TimeSpan? timeout, CancellationToken ct);

    /// <summary>The vectors of <paramref name="texts"/>, in order, within the client's own timeout.</summary>
    Task<EmbeddingsResult> EmbedAsync(IReadOnlyList<string> texts, CancellationToken ct) => EmbedAsync(texts, null, ct);

    /// <summary>The vector of one text, within <paramref name="timeout"/> (null: the client's own).</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="timeout"/> is not positive.</exception>
    Task<EmbeddingsResult> EmbedOneAsync(string text, TimeSpan? timeout, CancellationToken ct) => EmbedAsync([text], timeout, ct);

    /// <summary>The vector of one text, within the client's own timeout.</summary>
    Task<EmbeddingsResult> EmbedOneAsync(string text, CancellationToken ct) => EmbedOneAsync(text, null, ct);
}
