using System.Text.Json.Nodes;

namespace AgentKit.Fal;

/// <summary>What a fal call came to. Every call answers one of these; only the caller's own cancellation throws.</summary>
public enum FalCallOutcome
{
    /// <summary>2xx with a readable answer.</summary>
    Ok,
    /// <summary>401 / 403, or a key no header can carry (sent nowhere): the key is wrong, revoked or unusable.</summary>
    Unauthorized,
    /// <summary>A 4xx (or a 3xx, never followed) that won't change on a retry: validation, the content filter. Also an endpoint that is no fal endpoint (nothing sent).</summary>
    Refused,
    /// <summary>404: fal doesn't know the request (expired, or another account's), or a request id that can't be one (nothing sent).</summary>
    NotFound,
    /// <summary>Nothing was accepted, or the answer can be asked for again: a read that failed, a submit that never left, 429, 502, 503.</summary>
    Transient,
    /// <summary>
    /// A SUBMIT whose fate is unknown: it timed out after it was sent, the exchange broke off after it left, fal answered a
    /// 5xx other than 502 / 503 or a 408, or a 2xx that can't be read. fal may have queued (and will bill) the job, so
    /// submitting again could pay twice: the caller ends the job instead.
    /// </summary>
    Ambiguous,
}

/// <summary>One call's outcome.</summary>
/// <param name="Outcome">What the call came to.</param>
/// <param name="Value">The answer, when <see cref="FalCallOutcome.Ok"/>.</param>
/// <param name="HttpStatus">fal's status code when there was one.</param>
/// <param name="ErrorType">fal's <c>error_type</c> (or <c>detail[n].type</c>, or the <c>X-Fal-Error-Type</c> header) when it is a plain identifier; never fal's text, which can quote the prompt.</param>
public sealed record FalCall<T>(FalCallOutcome Outcome, T? Value = default, int? HttpStatus = null, string? ErrorType = null)
{
    /// <summary>Whether the call answered <see cref="FalCallOutcome.Ok"/>.</summary>
    public bool IsOk => Outcome == FalCallOutcome.Ok;
}

/// <summary>A submit fal took.</summary>
/// <param name="RequestId">fal's request id, a plain token: store it before anything else, so a restart re-polls instead of paying twice.</param>
/// <param name="StatusUrl">The status address fal answered (absolute http(s), no user info), or null. Kept for display; the client never calls it.</param>
/// <param name="ResponseUrl">The result address fal answered, or null. Never called.</param>
/// <param name="CancelUrl">The cancel address fal answered, or null. Never called.</param>
public sealed record FalSubmitted(string RequestId, string? StatusUrl, string? ResponseUrl, string? CancelUrl);

/// <summary>Where a request is in fal's queue.</summary>
public enum FalJobPhase
{
    /// <summary>Waiting for a runner.</summary>
    InQueue,
    /// <summary>Running.</summary>
    InProgress,
    /// <summary>Done, successfully or not (<see cref="FalJobState.Failed"/>).</summary>
    Completed,
}

/// <summary>A request's status.</summary>
/// <param name="Phase">Where it is.</param>
/// <param name="Failed">A COMPLETED request that carries an <c>error</c>: fal has no separate failed status.</param>
/// <param name="ErrorType">The failure's <c>error_type</c> when it is a plain identifier.</param>
/// <param name="QueuePosition">The position in the queue while <see cref="FalJobPhase.InQueue"/>, when fal says it.</param>
public sealed record FalJobState(FalJobPhase Phase, bool Failed = false, string? ErrorType = null, int? QueuePosition = null);

/// <summary>What cancelling a request came to.</summary>
public enum FalCancel
{
    /// <summary>200: taken out of the queue; it never runs.</summary>
    Removed,
    /// <summary>202: asked; it may still complete.</summary>
    Requested,
    /// <summary>400: it had already completed.</summary>
    AlreadyCompleted,
    /// <summary>404, or a request id that can't be one: fal doesn't know it.</summary>
    NotFound,
}

/// <summary>What a submit carries besides its input.</summary>
public sealed record FalSubmitOptions
{
    /// <summary>No options: nothing but the input and the key is sent.</summary>
    public static readonly FalSubmitOptions None = new();

    /// <summary>
    /// fal's server-side start deadline in seconds (<c>X-Fal-Request-Start-Timeout</c>): a job still waiting for a runner
    /// past it never starts and isn't billed. Null or not above zero sends no header.
    /// </summary>
    public int? StartTimeoutSeconds { get; init; }
}

/// <summary>fal's queue API: submit, status, result, cancel.</summary>
public interface IFalQueueClient
{
    /// <summary><c>POST {queue}/{endpoint}</c> with <paramref name="input"/>.</summary>
    Task<FalCall<FalSubmitted>> SubmitAsync(string apiKey, string endpoint, JsonObject input, FalSubmitOptions? options, CancellationToken ct);

    /// <summary><c>POST {queue}/{endpoint}</c> with <paramref name="input"/> and no options.</summary>
    Task<FalCall<FalSubmitted>> SubmitAsync(string apiKey, string endpoint, JsonObject input, CancellationToken ct) =>
        SubmitAsync(apiKey, endpoint, input, FalSubmitOptions.None, ct);

    /// <summary><c>GET {queue}/{owner}/{app}/requests/{id}/status</c>.</summary>
    Task<FalCall<FalJobState>> GetStatusAsync(string apiKey, string endpoint, string requestId, CancellationToken ct);

    /// <summary><c>GET {queue}/{owner}/{app}/requests/{id}</c>: fal's answer whole (<see cref="FalResult"/>).</summary>
    Task<FalCall<FalResult>> GetResultAsync(string apiKey, string endpoint, string requestId, CancellationToken ct);

    /// <summary><c>PUT {queue}/{owner}/{app}/requests/{id}/cancel</c>.</summary>
    Task<FalCall<FalCancel>> CancelAsync(string apiKey, string endpoint, string requestId, CancellationToken ct);
}
