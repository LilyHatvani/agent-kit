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

var query = await embeddings.EmbedOneAsync(question, TimeSpan.FromMilliseconds(1500), ct);   // one bound for the whole call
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
  `ApiKey`, `Model`. Optional: `Dimensions` (sent as `dimensions`, where the model offers a choice), `MaxDimensions`
  (the longest vector accepted, default 8,192), `Timeout` (for the whole call, default 30 s, at most 10 minutes; a call
  may pass its own), `BatchSize` (texts per request, default 10, DashScope's limit), `Clock` (the `TimeProvider` the
  timeout and a dated `Retry-After` run on), `Log`, `Transport`, `WrapTransport`. A base URL that breaks the rule below
  or an empty model throws `ArgumentException` at construction; a size that is not positive, `Dimensions` above
  `MaxDimensions`, or a timeout that is not positive or is above `EmbeddingsClient.MaxTimeout` throws
  `ArgumentOutOfRangeException`. `EmbeddingsClient.Refusal(uri)` says why a base URL is refused, for a host that checks
  its configuration at startup. The options' `ToString()` prints `ApiKey = ***`.
- **Single and batch.** `EmbedOneAsync(text, …)` and `EmbedAsync(texts, …)`. A batch longer than `BatchSize` goes as
  several requests, one after the other; the first that is not `Ok` is the answer for all. **One deadline covers the
  whole call**: every batch, and the reading and parsing of every answer. An empty list or an empty text is `BadRequest`,
  and nothing is sent. A per-call timeout that is not positive or is above `MaxTimeout` is the caller's mistake:
  `ArgumentOutOfRangeException`. A call on a disposed client throws `ObjectDisposedException`.
- **Outcomes** (`EmbeddingsResult.Outcome`):
  - `Ok`: `Vectors` holds one unit-length vector per text, in input order, all of one length; `Status` is the provider's
    (the last batch's). `RequestedDimensions` is the `dimensions` asked for, if any: the vectors are as they came, and a
    provider that ignored the request shows as `Detail = "dimensions_ignored"` (and one log line).
  - `Timeout`: the call's deadline passed, or a 408.
  - `RateLimited`: a 429, with `RetryAfter` when the provider sent one as a delay or a date.
  - `Unauthorized`: a 401 or 403, or a key no header can carry (empty, or anything but printable ASCII without spaces),
    which is then sent nowhere.
  - `BadRequest`: another 4xx (a wrong model name, a wrong path), any 3xx (never followed), or nothing to embed.
  - `ProviderError`: a 5xx (a 503 with its `RetryAfter`), or a 2xx that is not one finite, non-zero vector per text of
    one length no longer than `MaxDimensions`, or that is too large to read.
  - `Unreachable`: the connection failed (name resolution, refused, TLS, broken off).

  `Status` is the HTTP status when the provider answered. `RetryAfter` is at most an hour
  (`EmbeddingsClient.MaxRetryAfter`); a provider asking for longer is reported as an hour. `Detail` is a fixed token
  (`EmbeddingsDetail`) when the outcome alone doesn't say why: `malformed`, `wrong_count`, `bad_index`, `not_finite`,
  `zero_vector`, `mixed_lengths`, `too_many_dimensions`, `answer_too_large`, `dimensions_ignored`, `empty_input`,
  `unusable_key`; never the provider's text. `Transient` is true for `Timeout`, `RateLimited`, `ProviderError` and
  `Unreachable`; `Reason` is the outcome as `snake_case` for a status line. Only the caller's own cancellation throws.
- **How an answer is read.** Nothing is decompressed (no `Accept-Encoding` is sent; a compressed answer is
  `malformed`). A non-2xx is judged by its status alone; its body is never read, so a slow or endless error body costs
  nothing. A 2xx is read up to `texts × MaxDimensions × 32 bytes + 64 KiB` (64 MiB at most): a longer one is
  `ProviderError` with `answer_too_large`, refused before it is parsed. A vector longer than `MaxDimensions` is refused
  before it is allocated. JSON is read strictly: a byte order mark, a comment, trailing text or a property given twice
  is `malformed`; an `index` that is present must be an integer in range, used once (an answer without indices is read
  in order).
- **Helpers** (`EmbeddingVectors`): `Normalised` (unit length, or null for a zero vector or one with a NaN or an
  infinity); `Cosine` (the dot product: the cosine similarity of two unit vectors; a NaN gives NaN; vectors of two
  lengths throw; SIMD where the hardware has it, which may round the last bits differently from the scalar path, so
  compare with a tolerance); `TextHash` (SHA-256 of the UTF-8 text, stable across platforms; no line-ending or Unicode
  normalisation, and a lone surrogate becomes U+FFFD), so a host knows a stored vector is stale without keeping the text
  twice.
- **Lifetime.** One client is meant to live as long as the host and is safe to share between threads: it owns its
  connection pool (connections renewed every 5 minutes). With `Transport` the host owns that handler, and disposing the
  client leaves it alone.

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
- **Follow a redirect** (a 3xx is `BadRequest`), keep a cookie, or decompress an answer.
- **Log or return a text, the provider's body or the key.** `Log` gets one line per call that did not answer `Ok` (or
  answered it with `dimensions_ignored`): the reason, the detail, the status, the latency, how many texts and the model.
  A repeat of the same line is said once until a call answers `Ok`. A log that throws changes nothing.
- **Throw for what the provider or the network did**, retry, or call a language model.

## Why not AgentKit.Fetch

Fetch guards an address someone else chose (an agent's picture URL, a browser's push endpoint) by refusing private and
loopback addresses at connect time. Here the owner chose the address, and a model on her own machine
(`http://127.0.0.1:11434/v1`) is a valid choice that Fetch would refuse. The guard this needs is the narrower one above:
https or a loopback literal, and the key never follows a redirect. A host that wants Fetch's guard as well (say, for a
base URL its users type in) passes `Transport = GuardedHttp.CreateHandler()` (redirects off, Fetch's default) and
disposes it itself; `WrapTransport` puts a `DelegatingHandler` of the host's own around the client's transport instead.
