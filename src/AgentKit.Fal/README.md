# AgentKit.Fal

fal.ai's queue API, as outcomes rather than exceptions: submit, status, result, cancel. A paid submit whose fate is unknown
is never sent twice, the key only goes to fal (or a loopback mock), and fal's error text never comes back, only its error
type (a result's 2xx body is handed back whole, in `FalResult.Raw`). It is lifted from the two copies that had grown apart: Echo of Dreams' `FalQueueClient` (picture generation) and
the vision studio's (its superset: cancel, queue position, the raw result, fal's addresses).

```csharp
using var fal = new FalQueueClient(new FalQueueClientOptions { Log = line => logger.LogInformation("{Line}", line) });

var submitted = await fal.SubmitAsync(key, "fal-ai/flux-2", new JsonObject { ["prompt"] = prompt },
    new FalSubmitOptions { StartTimeoutSeconds = 240 }, ct);
switch (submitted.Outcome)
{
    case FalCallOutcome.Ok: await store.SaveRequestIdAsync(submitted.Value!.RequestId); break; // before anything else
    case FalCallOutcome.Ambiguous: /* fal may have queued (and will bill) it: end the job, never submit again */ break;
    case FalCallOutcome.Transient: /* nothing was taken: submitting again is safe */ break;
    default: /* Unauthorized, Refused (ErrorType says why), NotFound */ break;
}

var status = await fal.GetStatusAsync(key, "fal-ai/flux-2", requestId, ct);   // InQueue (QueuePosition), InProgress, Completed (Failed?)
var result = await fal.GetResultAsync(key, "fal-ai/flux-2", requestId, ct);   // fal's answer whole: result.Value!.Raw
var urls = result.Value!.ImageUrls();                                          // images[n].url (or image.url), in order
var flagged = result.Value.FlaggedNsfw();                                      // the provider's own checker
var cancel = await fal.CancelAsync(key, "fal-ai/flux-2", requestId, ct);      // Removed, Requested, AlreadyCompleted, NotFound
```

## What it holds to

- **Outcomes.** `Ok`, `Unauthorized` (401/403, or a key no header can carry: sent nowhere), `Refused` (a 4xx or an
  unfollowed 3xx; an endpoint that is no `owner/app[/path]` answers `Refused` with `ErrorType = "invalid_endpoint"` and
  sends nothing), `NotFound`, `Transient`, `Ambiguous`. Only the caller's own cancellation throws.
- **A submit is never paid twice.** `Ambiguous` is a submit that timed out after it was sent, broke off after it left,
  got a 5xx other than 502/503 or a 408, or got a 2xx that can't be read. `Transient` for a submit means it never left
  (connection, name resolution, TLS) or fal said 429/502/503. A submit rides a connection of its own
  (`Connection: close`, an unpooled transport), so the transport can never silently send it again on a stale pooled
  connection. The client never retries anything; fal retries on its side.
- **Reads can be asked again.** Any failed status, result or cancel is `Transient`.
- **The key goes to fal only.** The base is `https://queue.fal.run/`. The one override, `LoopbackOverride`, is accepted
  only for an http(s) address on a loopback IP literal (`LoopbackAddress`: 127/8, ::1, ::ffff:127/104; never a name,
  not even `localhost`); any other override throws at construction. Status, result and cancel go to the owner/app path
  computed from the endpoint, never to the addresses fal answered. No redirect is followed, no cookie kept, and a mock is
  reached without the system proxy (over http a proxy would carry the key in clear). fal itself goes through the system
  proxy when one is set, as both copies did.
- **Every answer is read strictly.** A property given twice (`{"request_id":"a","request_id":"b"}`) makes an answer
  unreadable: `Ambiguous` for a submit, `Transient` for a read, never an exception after fal took the job. An answer
  past 4 MiB is not read either. An answer is decoded as UTF-8 (RFC 8259), whatever charset it names: an unknown one
  (`charset=bogus`) no longer throws out of a submit fal took.
- **fal's text is never kept.** `ErrorType` is fal's `error_type`, else the first `detail[n].type`, else the
  `X-Fal-Error-Type` header, and only when it is a plain identifier (64 characters at most). fal's messages can quote the
  prompt.
- **Logs** (`Options.Log`): one line per call that did not answer Ok, including one refused before anything was sent (a
  key no header can carry, an endpoint or request id that can't be fal's, which are not repeated). It gives the step,
  endpoint, status or failure, latency, request id and the outcome it was taken as. A read failing the same way again
  for the same request (or the same refused endpoint or id) is said once; the memory keeps the 1,024 keys used
  last (a repeat counts as a use) and lets the least recent go, so a long-running host doesn't keep every request it
  ever looked at. A refused endpoint or id is never written into a line (an id can hold a line break) and is remembered
  only as a SHA-256: a refused call's key is `<step> <kind> <sha256 hex>` (80 characters at most), a sent request's is
  `<step> <request id>` (207 at most), and at most 1,024 are kept. An endpoint is at most 256 characters; a longer one is
  refused like any other that isn't fal's. Limit: a host polling more than 1,024 failing requests in turn says every poll, since each has been
  let go before it comes round again. Never a prompt, a body or a key.

## Where the two copies differed, and what the package kept

| | Echo of Dreams | vision studio | AgentKit.Fal |
| --- | --- | --- | --- |
| Submit answer | the request id | `FalSubmitted` (id + fal's addresses, kept only when http(s) without user info) | vision's |
| Start deadline | `startTimeoutSeconds` → `X-Fal-Request-Start-Timeout` when > 0 | none | EoD's, as `FalSubmitOptions.StartTimeoutSeconds` |
| Result | image URLs + NSFW flag; no image = unreadable (Transient) | the raw answer | the raw answer, plus EoD's readers `ImageUrls()` / `FlaggedNsfw()`. An answer with no picture is `Ok` with no URLs: the caller treats that as Transient (below) |
| A model answering one `image` (no `images` array) | unreadable, retried until the deadline | raw | `ImageUrls()` reads `image.url` when there is no `images` array: widened; EoD's picture models all answer `images` |
| Cancel, queue position | no | yes | yes |
| `Failed` | an `error` in any phase | an `error` on COMPLETED only | vision's (fal has no failed status; EoD reads `Failed` only after COMPLETED, so nothing changes there) |
| Submit 408 / other 5xx (501, 505, 522…) | 408 Transient; only 500/504 Ambiguous | Ambiguous | vision's: stricter about paying twice |
| `X-Fal-Error-Type` header | not read | read | read |
| A bad endpoint | `ArgumentException` from the call | `Refused` + `invalid_endpoint`, nothing sent | vision's |
| Empty path segment (`fal-ai//x`) | skipped | refused | refused |
| A request id that can't be one | escaped and sent | `NotFound`, nothing sent | vision's |
| Key check | trimmed; any control character refused (logged at Info); header errors caught | printable ASCII without spaces | vision's: also refuses a space or a non-ASCII character inside the key, which no fal key (`<id>:<secret>`) holds. Logged, as EoD did |
| Transport | EoD's shared guarded handler (`LoopbackOnlyEgress`) | its own two (pooled reads, unpooled submits), 4 MiB answer cap | vision's, with `WrapTransport` so a host can put its guard around them |
| Override that isn't loopback | logged and ignored (falls back to fal) | throws at construction | throws; a host that wants EoD's fall-back decides before it builds the client |
| Logging | EoD's `ILogger`: Info on failures, Debug with latency on every call | `Action<string>`, failures only, once per repeat, remembered forever | vision's, lines start `fal ` (vision's said `generation: fal `); refusals before sending are logged too; the once-per-repeat memory is bounded |
| Duplicate properties in an answer | tolerated (`JsonDocument`); a non-object 2xx threw | a lazy `JsonObject`: an `ArgumentException` on first read | unreadable (see above), never a throw |
| Proxy | the host's `LoopbackOnlyEgress.PoolPerSwitch` | the system proxy, mock included | the system proxy for fal, none for a mock |

Nothing either copy did is dropped, with two exceptions. EoD's Debug line for every successful call is gone: the package
only logs failures. EoD's fall-back to fal on a bad override is now the host's decision. Every other difference is a
row above.

## Moving a consumer over (not done yet: it waits for a published version)

**Echo of Dreams** (`server/EchoOfDreams.Core/Media/Generation/FalQueueClient.cs`):
- Delete its `IFalQueueClient`, `FalCall`, `FalCallOutcome`, `FalJobPhase`, `FalJobState`, `FalJobResult` and
  `FalQueueClient`; reference `AgentKit.Fal` (exact version pin, auditor first).
- **Replace the registration; don't leave it.** `MediaGenerationServiceCollectionExtensions`'
  `TryAddSingleton<IFalQueueClient, FalQueueClient>()` still compiles against the package (its constructor's only
  parameter is optional) and would build a client with no egress guard, no mock and no log: on a probe host, paid calls
  to real fal. Register a factory instead:
  `new FalQueueClient(new() { LoopbackOverride = …, WrapTransport = h => LoopbackOnlyEgress.Guard(h), Log = line => logger.Log(LogLevel.Info, $"[FalQueue] {line}") })`.
  Resolve `MediaGeneration:FalQueueBaseUrl` through `LoopbackOverride.Resolve` first (it keeps its log-and-ignore) and
  pass the result only when it isn't fal's own address; its output always passes the package's rule. `PoolPerSwitch`
  (the probe host's proxy switch) has no seam here; `Guard` alone makes a refused send a `ConnectionError`, which
  reads as `Transient` as before.
- `MediaGenerationJobProcessor`:
  - `SubmitAsync(key, model, input, remaining, ct)` becomes `SubmitAsync(key, model, input, new FalSubmitOptions { StartTimeoutSeconds = remaining }, ct)`,
    and the request id is `submit.Value!.RequestId`.
  - After a result `Ok`, check `result.Value!.ImageUrls()` for no URLs FIRST, inside the `Transient` retry loop (an
    empty list is `Transient`, as the old client answered), and only then read `FlaggedNsfw()` and `ImageUrls()[0]`.
  - A bad model id is `Refused` + `invalid_endpoint` now, not an exception.
- Tests that change with it:
  - `MediaGenerationFakes.ScriptedFal`, and `RetryingSubmitFal` and `StealingSubmitFal` in
    `MediaGenerationJobProcessorTests`, implement the package's interface (the 5-argument submit, `CancelAsync`).
  - `MediaGenerationJobProcessorTests` builds the real client with the old `(IConfiguration, ILoggerFactory)`
    constructor: build it through the new registration. `FalLiveProbeTests` too.
  - `LoopbackOnlyEgressTests` reflects the old client's private static `SharedHandler` to prove the guard is on. The
    package has no such field: replace those cases with one that resolves `IFalQueueClient` from the real
    `AddMediaGeneration` container with the egress switch forced on, submits to the default host, and asserts
    `Transient` with no socket opened.
  - `ProviderLoopbackOverrideTests` pins the `queue.fal.run` literal inside the deleted file. Point that rule at the
    package's `FalQueueClient.FalQueue`, or at the registration that uses it.
  - `FalQueueClientTests.cs` is deleted; its cases live in this package's tests.

**vision studio** (`studio/src/Studio.Providers/FalQueue.cs`, `FalQueueClient.cs`):
- Delete both files and keep `LoopbackAddress` (it is the package's); swap `using Studio.Providers` for `using AgentKit.Fal`.
- `GenerationSetup.Fal`: `new FalQueueClient(new() { LoopbackOverride = mock, Log = log })`.
- The runner's `got.Raw` is unchanged. Log lines start `fal ` instead of `generation: fal `.
- `Studio.Api.Tests`' `StandInFal` (`GenerationRig.cs`) implements the 4-argument submit only. The package's abstract
  submit has 5 (`FalSubmitOptions? options`), the 4-argument one is a default method: implement the 5-argument one.
- `Studio.Providers.Tests` moves here (`tests/AgentKit.Fal.Tests`), so the studio keeps only its runner's tests.
