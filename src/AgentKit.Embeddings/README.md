# AgentKit.Embeddings

The OpenAI-compatible embeddings call (`POST {base}/embeddings`), as outcomes rather than exceptions: one text or a
batch in, unit-length vectors out, or a reason. The provider is configuration, not code: OpenAI, Qwen through
DashScope's compatible mode and local servers (Ollama, llama.cpp, vLLM) answer the same shape. The key only goes to the
configured base URL, and the provider's text never comes back. Extracted from Relay, which embeds its records for search
and duplicate suggestions; Echo of Dreams embeds with Qwen too.

```csharp
using var embeddings = new EmbeddingsClient(new EmbeddingsClientOptions
{
    BaseUrl = new Uri("https://dashscope-intl.aliyuncs.com/compatible-mode/v1"),   // an example, not a default
    ApiKey = key,
    Model = "text-embedding-v4",
    Dimensions = 512,
    Log = line => logger.LogWarning("{Line}", line),
});

var r = await embeddings.EmbedAsync(texts, ct);                     // sent BatchSize (10) at a time, in turn
switch (r.Outcome)
{
    case EmbeddingsOutcome.Ok: Store(r.Vectors!); break;              // one unit vector per text, in input order
    case EmbeddingsOutcome.RateLimited: Later(r.RetryAfter); break;   // r.Transient: asking again later can work
    case EmbeddingsOutcome.Unauthorized: CheckTheKey(); break;        // nothing works until the key is fixed
    default: /* Timeout, ProviderError, Unreachable: later; BadRequest: the model, the URL or the text */ break;
}

var query = await embeddings.EmbedOneAsync(question, TimeSpan.FromMilliseconds(1500), ct);   // a bound for a request path
if (query.Outcome == EmbeddingsOutcome.Ok)
{
    var similarity = EmbeddingVectors.Cosine(query.Vectors![0], stored);   // unit vectors: the dot product
}
var stale = !EmbeddingVectors.TextHash(text).AsSpan().SequenceEqual(storedHash);   // SHA-256 of the UTF-8 text
```

`IEmbeddingsClient` is the contract (`EmbedAsync` and `EmbedOneAsync`, each with or without a per-call timeout, the
`CancellationToken` last); `EmbeddingsClient` is the one implementation.

## The contract

- **Options** (`EmbeddingsClientOptions`). Required: `BaseUrl` (the OpenAI-compatible root, without `/embeddings`),
  `ApiKey`, `Model`. Optional: `Dimensions` (sent as `dimensions`, where the model offers a choice), `Timeout` (per
  request, default 30 s; a call may pass its own), `BatchSize` (texts per request, default 10, DashScope's limit),
  `Clock` (the `TimeProvider` the timeouts and a dated `Retry-After` run on), `Log`, `Transport`, `WrapTransport`.
  A base URL that breaks the rule below, an empty model, or a size or timeout that is not positive throws
  `ArgumentException` at construction; `EmbeddingsClient.Refusal(uri)` says why first, for a host that checks its
  configuration at startup.
- **Single and batch.** `EmbedOneAsync(text, …)` and `EmbedAsync(texts, …)`. A batch longer than `BatchSize` goes as
  several requests, one after the other; the first that is not `Ok` is the answer for all, and two batches whose vectors
  differ in length are a `ProviderError`. An empty list or an empty text is `BadRequest`, and nothing is sent. A
  per-call timeout that is not positive is the caller's mistake: `ArgumentOutOfRangeException`.
- **Outcomes** (`EmbeddingsResult.Outcome`):
  - `Ok`: `Vectors` holds one unit-length vector per text, in input order, all of one length.
  - `Timeout`: no answer within the bound, or a 408.
  - `RateLimited`: a 429, with `RetryAfter` when the provider sent one as a delay or a date.
  - `Unauthorized`: a 401 or 403, or a key no header can carry (empty, or anything but printable ASCII without spaces),
    which is then sent nowhere.
  - `BadRequest`: another 4xx (a wrong model name, a wrong path), a redirect (never followed), or nothing to embed.
  - `ProviderError`: a 5xx, or a 2xx that is not one finite, non-zero vector per text of one length, or that holds a
    property twice.
  - `Unreachable`: the connection failed (name resolution, refused, TLS, broken off), or the answer passed 64 MiB.

  `Status` is the HTTP status when the provider answered; `Transient` is true for `Timeout`, `RateLimited`,
  `ProviderError` and `Unreachable`; `Reason` is the outcome as `snake_case` for a status line. Only the caller's own
  cancellation throws.
- **Helpers** (`EmbeddingVectors`): `Normalised` (unit length, or null for a zero vector or one with a NaN), `Cosine`
  (the dot product of two unit vectors, SIMD where the hardware has it; vectors of two lengths throw) and `TextHash`
  (SHA-256 of the UTF-8 text, so a host knows a stored vector is stale without keeping the text twice).
- **Lifetime.** One client is meant to live as long as the host: it owns its connection pool (connections renewed
  every 5 minutes). With `Transport` the host owns that handler, and disposing the client leaves it alone.

## What the host implements or decides

Where vectors are stored and how (a `vector` column, a blob, memory); which texts to embed and when (a background job,
not the request that writes the record); when a vector is stale (`TextHash` helps); its backoff, since the client
retries nothing (`Transient`, `RetryAfter`); how similarity is used (ranking, a threshold for suggestions, mixing with
full-text search); what it shows when the key is refused; and which vectors may be compared, since vectors of two
models (or two `Dimensions`) never are.

## What it never does

- **Send the key anywhere but the base URL's host.** Every request is `POST {BaseUrl}/embeddings` with
  `Authorization: Bearer`. The base URL is https, or http(s) on a loopback IP literal (127.0.0.0/8, `::1`,
  `::ffff:127.0.0.0/104`; never a name, not even `localhost`: the rule AgentKit.Fal's `LoopbackAddress` holds), with no
  user, query or fragment. A loopback base is reached without the system proxy, which over http would carry the key in
  clear; any other base through it.
- **Follow a redirect** (a 3xx is `BadRequest`) or keep a cookie.
- **Log or return a text, the provider's body or the key.** `Log` gets one line per call that did not answer `Ok`: the
  reason, the status, the latency, how many texts and the model. A repeat of the same reason is said once until a call
  succeeds. A log that throws changes nothing.
- **Throw for what the provider or the network did**, retry, or call a language model.

## Why not AgentKit.Fetch

Fetch guards an address someone else chose (an agent's picture URL, a browser's push endpoint) by refusing private and
loopback addresses at connect time. Here the owner chose the address, and a model on her own machine
(`http://127.0.0.1:11434/v1`) is a valid choice that Fetch would refuse. The guard this needs is the narrower one above:
https or a loopback literal, and the key never follows a redirect. A host that wants Fetch's guard as well (say, for a
base URL its users type in) passes `Transport = GuardedHttp.CreateHandler()` (redirects off, Fetch's default) and
disposes it itself; `WrapTransport` puts a `DelegatingHandler` of the host's own around the client's transport instead.

## Moving Relay over (not done yet: it waits for a published version)

Relay's `server/Relay.Server/Embeddings/Kit` is this package as it was lifted. To move over: delete the folder and its
tests (`Relay.Server.Tests/EmbeddingsKit`, now here), reference `AgentKit.Embeddings` (exact version pin), and swap
`using Relay.Embeddings.Kit` for `using AgentKit.Embeddings`. What changed on the way:

- The per-call timeout moved before the token: `EmbedAsync(texts, ct, timeout)` is `EmbedAsync(texts, timeout, ct)`,
  and `EmbedOneAsync(text, ct, timeout)` is `EmbedOneAsync(text, timeout, ct)` (the old order no longer compiles). A
  timeout that is not positive throws `ArgumentOutOfRangeException` up front.
- `IEmbeddingsClient` is new; `EmbeddingsClient` implements it.
- `LoopbackAddress` is internal: Relay used it only inside the kit. `EmbeddingsClient.Refusal` is unchanged.
- Two batches of different vector lengths are now logged like any other `ProviderError`; `TextHash(null)` throws
  `ArgumentNullException` by name.
