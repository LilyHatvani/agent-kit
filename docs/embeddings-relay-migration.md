# Moving Relay onto AgentKit.Embeddings

Relay's `server/Relay.Server/Embeddings/Kit` is where `AgentKit.Embeddings` was lifted from. The package is the source of
truth from here; Relay moves over in one commit, once a version with the hardening below is published. This note stays
in the repository and is not packed (the package README is for every user, not this one move).

## The move

- Delete `server/Relay.Server/Embeddings/Kit` and `Relay.Server.Tests/EmbeddingsKit` (its cases live in
  `tests/AgentKit.Embeddings.Tests`).
- Reference `AgentKit.Embeddings` with an exact version pin, and swap `using Relay.Embeddings.Kit` for
  `using AgentKit.Embeddings`. `EmbeddingSettings` keeps calling `EmbeddingsClient.Refusal`; it is unchanged.

## What changed since the kit (0.1.21)

- **The per-call timeout comes before the token**: `EmbedAsync(texts, ct, timeout)` is `EmbedAsync(texts, timeout, ct)`
  (`EmbeddingProvider.EmbedAsync` is the one call site), and `EmbedOneAsync(text, ct, timeout)` is
  `EmbedOneAsync(text, timeout, ct)`. The old order does not compile.
- **The timeout bounds the whole call**, every batch and the reading of every answer, not each request. Relay's
  `EmbeddingJob` takes `BatchSize` records per call and the client sends `BatchSize` texts per request, so each of its
  calls is one request and `WorkerTimeout` means what it did; a call with more texts than `BatchSize` would now share
  one deadline. `QueryTimeout` is one text, so it is unchanged.
- **Timeouts are bounded**: positive and at most `EmbeddingsClient.MaxTimeout` (10 minutes), at construction and per
  call; otherwise `ArgumentOutOfRangeException`.
- **Vector length is bounded**: `EmbeddingsClientOptions.MaxDimensions` (default `EmbeddingsClient.DefaultMaxDimensions`,
  8,192); a longer vector is `ProviderError` with `Detail = "too_many_dimensions"`. `Dimensions` above `MaxDimensions`
  throws at construction.
- **A provider that ignores `Dimensions`** still answers `Ok` with the vectors as they came, and now says so:
  `EmbeddingsResult.RequestedDimensions` is what was asked, `Detail` is `"dimensions_ignored"`, and one log line says it.
  A host that stores vectors of one length checks `Vectors[0].Length` against the column, as before.
- **`EmbeddingsResult.Detail`** (tokens in `EmbeddingsDetail`) says why a `ProviderError`, `BadRequest` or
  `Unauthorized` came about, where the outcome alone doesn't; log lines carry it.
- **Answers are read differently**: nothing is decompressed; a non-2xx is judged by its status and its body never read
  (a 429 keeps its `Retry-After` however slowly its body comes; a 401 with a huge body is `Unauthorized`, not
  `Unreachable`); a 2xx past the read cap is `ProviderError` with `answer_too_large` (it was `Unreachable`). `RetryAfter`
  is at most an hour and also comes with a 503 (`ProviderError`).
- **Ok carries the provider's status** (it was always 200).
- **Stricter reading**: an `index` that is present but not an integer is refused (`bad_index`); a base URL with an empty
  user (`https://@host/`) is refused.
- **`EmbeddingsClientOptions.ToString()`** prints `ApiKey = ***`.
- **`IEmbeddingsClient`** is the contract; `LoopbackAddress` is internal; a call after `Dispose` throws
  `ObjectDisposedException`; `TextHash(null)` throws `ArgumentNullException`.

Relay's own copy is gaining `MaxDimensions`, a key-free `ToString` and a signal for ignored dimensions in parallel. Its
names may differ from the package's: on the move, the package's names above are the ones that stay.
