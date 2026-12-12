# Changelog

Per package, newest first. Versions are `0.1.<CI run number>`; an entry names the first version that carries it.

## AgentKit.Embeddings

### Unreleased

Hardening after an adversarial review of 0.1.21. The API changes are additive.

- **Behaviour changes.**
  - **The timeout bounds the whole call**, every batch and the reading and parsing of every answer, where it bounded each
    request (10 texts at batch size 2 with a 1 s timeout could take 4.5 s). The option, the README and the per-call
    argument now all mean this.
  - **An answer too large to read is `ProviderError`** with `Detail = "answer_too_large"` and its status, where it was
    `Unreachable`. The read cap now follows the request: `texts × MaxDimensions × 32 bytes + 64 KiB`, at most 64 MiB.
  - **A non-2xx answer's body is no longer read**: it is judged by its status alone. A 429 whose body drips keeps its
    `Retry-After` (it became `Timeout`); a 401 with a huge body is `Unauthorized` (it became `Unreachable`, which a caller
    retries for ever).
- **Fixed:** a broken compressed answer (gzip, deflate, br) threw `InvalidDataException` or `InvalidOperationException`
  out of the client, and a 199 KiB gzip answer was inflated to 248 MiB. Nothing is decompressed now (no
  `Accept-Encoding` is sent; a compressed answer is `ProviderError`, `malformed`), and any failure of a host's own
  `Transport` while sending or reading is an outcome, never an exception.
- **Fixed:** `EmbeddingsClientOptions.ToString()` printed the API key; it prints `ApiKey = ***`.
- **Fixed:** vector length was unbounded and parsing ran past the timeout (a 33,000,000-number vector came back `Ok`
  after 5.4 s against a 1.5 s timeout, having allocated 1.48 GB). `EmbeddingsClientOptions.MaxDimensions` (default
  `EmbeddingsClient.DefaultMaxDimensions`, 8,192) refuses a longer vector before it is allocated (`ProviderError`,
  `too_many_dimensions`), and parsing runs under the call's deadline.
- **Fixed:** a timeout of 60 days or `TimeSpan.MaxValue` was accepted and then threw on every call; a timeout above
  `EmbeddingsClient.MaxTimeout` (10 minutes) is now refused with `ArgumentOutOfRangeException`, at construction and per
  call.
- **Fixed:** `Retry-After: 2147483647` gave 24,855 days; `RetryAfter` is at most `EmbeddingsClient.MaxRetryAfter` (an
  hour), and a 503 carries it too.
- **Fixed:** `Ok` reported 200 whatever the provider said; it reports the provider's status. An `index` that is present
  but not an integer was read by position; it is `bad_index`. A base URL with an empty user (`https://@host/`) was
  accepted; it is refused, as AgentKit.Fal's rule does.
- **Added:** `EmbeddingsResult.Detail` (a fixed token from `EmbeddingsDetail`, never the provider's text, also in the log
  line) and `EmbeddingsResult.RequestedDimensions`: a provider that ignores `dimensions` still answers `Ok` with the
  vectors as they came, and says so (`dimensions_ignored`, one log line).
- **Docs:** `TextHash` (SHA-256 of UTF-8, no normalisation, lone surrogates as U+FFFD), `Cosine` (the dot product; NaN
  propagates; SIMD and scalar may round differently), a call after `Dispose` throws `ObjectDisposedException`, a byte
  order mark before the JSON is `malformed`. What Relay changes to move over is now in
  [docs/embeddings-relay-migration.md](docs/embeddings-relay-migration.md), not in the packed README.
- **Tests:** 63 cases added: each fix above, and the README's claims that had none (the read cap, a duplicated
  property, non-finite values, a zero vector, two batches of different lengths, 403 and 408, `Retry-After` as a date, a
  fragment and an empty user refused, an IPv4-mapped loopback accepted, no cookies, a `Log` that throws, the "said once"
  rule starting over after an Ok, a host's `Transport` not disposed, `WrapTransport`, the `TimeProvider` running the
  timeout, every 3xx to another host with no request reaching it, a shuffled `index`); the loopback rule's cases now
  state the expected answer as well as Fal's agreement.

### 0.1.21

- **First release.** `EmbeddingsClient` (`IEmbeddingsClient`) over `EmbeddingsClientOptions` (base URL, key, model,
  optional `dimensions`, timeout, batch size, `TimeProvider`, log, transport): the OpenAI-compatible
  `POST {base}/embeddings`, one text (`EmbedOneAsync`) or a batch (`EmbedAsync`, sent `BatchSize` at a time, in turn),
  each with an optional per-call timeout. `EmbeddingsResult` is `Ok` with one unit-length vector per text in input
  order, or `Timeout`, `RateLimited` (with the provider's `Retry-After`), `Unauthorized`, `BadRequest`,
  `ProviderError` or `Unreachable`, never an exception; only the caller's own cancellation throws. The key goes only to
  the base URL, which is https or a loopback IP literal (a local model); no redirect is followed and no provider text
  or key is kept or logged. `EmbeddingVectors`: `Normalised`, `Cosine`, `TextHash`. Not built on AgentKit.Fetch, which
  refuses the loopback address an owner's local model needs; `Transport` takes Fetch's handler where a host wants it.
  Lifted from Relay's embeddings kit; the per-call timeout now comes before the `CancellationToken`. DashScope's
  compatible mode (`https://dashscope-intl.aliyuncs.com/compatible-mode/v1`, `text-embedding-v4`) is named only as an
  example; no real provider was called from the build environment, only the tests' fake on loopback.

## @dream-agent-kit/tooling (npm)

### Unreleased

- **First release**, the first npm package in agent-kit (workspaces under `packages/`, plain ESM with type
  declarations, no dependencies, `node --test`; CI tests and packs it as `0.1.<run>` and publishes through npm's
  Trusted Publishing). Lifted from Relay's `scripts/` and `pwa/scripts/` and their Echo of Dreams originals; the README
  lists where they differed and what each host changes to move over.
  - `railway`: `resolveRailwayBinary` (the real `railway.exe` on Windows), `railwayArgs`, and `createRailway`'s
    `json`, `variables` (only the keys asked for) and `variableNames`. A failure names the command and stderr with every
    variable value the arguments carry and the Railway tokens redacted; stdout never reaches an error. Bin
    `agentkit-railway`, which prints a failure to start the CLI as one redacted line.
  - `bundle-budget`: the eager payload out of index.html; absolute limits and a recorded size plus slack; lazy-only
    chunks, fonts, a named file the build lacks. Bin `agentkit-bundle-budget`.
  - `contrast`: CSS Color 4 colour parsing, WCAG 2.x ratios with translucent foregrounds composited, theme blocks read
    out of a stylesheet, each pair on its worst ground with washes, unreadable colours failing. Bin `agentkit-contrast`.
- **Fixed:** `bundle-budget` read only quoted attributes, so `<script type="module" src=/assets/index-abc.js>` (an
  unquoted `src`, `type`, `rel` or `href`) left the entry out of the eager payload and measured it as a lazy chunk: the
  initial-size budget passed while the real payload was over it. index.html's tags are now read the way HTML reads
  them (double-quoted, single-quoted or unquoted values, by exact attribute name; comments skipped, but a `<!--` inside
  a script, style, title or textarea is text; `<!-->` and `<!--->` are empty comments). A tag that can't be read (an
  unclosed or stray quote, as in `title=Don't`) is an error, and so is a module script whose `src` is empty or a
  `modulepreload` or stylesheet whose `href` is. An inline module script is not an entry, and a page with only inline
  ones says so. A protocol-relative `//host/…` address is external, like `https:`, and not measured.

## @dream-agent-kit/tokens (npm)

### Unreleased

- **First release.** `tokens.css`: the colour roles EoD and Relay share, neutral light and dark defaults in the
  cascade layer `agentkit-tokens`; `focus.css`: the keyboard focus ring; `motion.css`: the reduced-motion contract (the device or
  `data-reduced-motion`, collapsed to 0.01ms and one iteration). The JS half: `TOKEN_NAMES`, `defaults`,
  `contrastPairs` (held by the tests), `focusRing`, `cssVar`, and `prefersReducedMotion`,
  `setReducedMotionPreference`, `subscribeReducedMotion`, `motionSafeDuration`, `motionSafeTransition`. From EoD's
  `shared/styles` by way of Relay's PWA.
## AgentKit.Postgres

### Unreleased

- **First release.** Lifted from Relay (`Migrator.cs`, `WorkerLease.cs`, the event guard), taking Echo of Dreams'
  behaviour where it was stronger; the README lists where they differed and what each changes to move over.
  - `AppendOnly.GuardSql(table, clearable…)` attaches `fn_guard_append_only` (from `PostgresSchema.ReadScript()`):
    DELETE, TRUNCATE and every UPDATE refused with SQLSTATE `23001`, except clearing a named single-column foreign key
    once the row it points at is gone (`ON DELETE SET NULL`).
  - `WorkerLeases` on `worker_cursor`: `ClaimAsync` answers `Claimed` (a claim id and the window (from, to]), `Held`,
    `NotDue` or `NothingNew`, never throwing for those. A per-key try-lock, database time only, an abandoned lease
    taken over after it runs out, the window held behind the oldest open transaction (`LeaseOptions.MaxHold`, off with
    zero). `FinishAsync` moves the mark, `ReleaseAsync` leaves it; both answer false once the claim lost its lease.
  - `Migrator.RunAsync`: each `MigrationScript` once, in its own transaction with the `schema_migrations` row that
    records it, under a session advisory lock on an unpooled connection; `LockTimeout` per attempt, `LockRetryFor` to
    retry a script that timed out on a lock, no command timeout unless `CommandTimeout` sets one, `AfterScripts` for
    grants and seeds under the lock; `MigrationScript.FromEmbeddedResources` refuses a prefix nothing matches. A failed script
    throws `MigrationFailedException` naming it, with nothing of it applied.
## AgentKit.Storage

### Unreleased

- **First release.** `S3Presigner` over `S3BucketOptions` (endpoint, bucket, region, key pair, path-style or
  virtual-hosted; `FromVariables` reads the `AWS_*` set a Railway bucket gives, or the host's own names):
  `PresignPut` signs `Content-Length` and `Content-Type` (and, optionally, `x-amz-checksum-sha256`), so the bucket
  takes exactly that size and type or refuses it; `PresignGet` signs `response-content-disposition` and
  `response-content-type`; `Presign` signs any other method. Every URL is signed at the whole second an injectable
  `TimeProvider` reads and `ExpiresAt` is its real end; a window is whole seconds, 1 s to 7 days. The endpoint's scheme
  and port are the URL's (plain `http` stays allowed, for local mocks). Inputs that can't sign a working URL are
  refused up front: a control character anywhere in a signed header value, a content type or a query parameter
  (checked before trimming), a header name that isn't an RFC 7230 token or repeats another by case, a `.`/`..` bucket
  or key segment. No refusal's message carries the key, the refused value or the secret, and neither `ToString`
  prints the secret, the endpoint's user info or a signature. `SigV4QueryPresigner` is the clock-free primitive
  underneath, lifted from Echo of Dreams with Relay's and Agent Blog's virtual-hosted helpers, and signs byte for byte
  as EoD's does (header values trimmed only). Pinned by AWS's published presigned-URL example, Echo of Dreams' upload
  PUT and a path-style attachment GET from EoD's own signer. The README lists where the copies differed and what each
  consumer changes to move over.

## AgentKit.Fal

### Unreleased

- **First release.** `FalQueueClient` (`IFalQueueClient`): fal.ai's queue API, submit, status, result and cancel,
  answered as outcomes (`Ok`, `Unauthorized`, `Refused`, `NotFound`, `Transient`, `Ambiguous`), never exceptions.
  A submit whose fate is unknown is `Ambiguous`, so it is never paid twice. A submit rides a connection of its own. The
  key goes only to `https://queue.fal.run/` or a loopback IP literal (`LoopbackAddress`), status, result and cancel
  use the owner/app path, and redirects are never followed. Only fal's error type is kept, never its text.
  `FalSubmitOptions.StartTimeoutSeconds` sends fal's start deadline. `FalResult` is the answer whole, with
  `ImageUrls()` and `FlaggedNsfw()`. Lifted from Echo of Dreams' and the vision studio's copies; the README lists
  where they differed and what each consumer changes to move over.

## AgentKit.Export

### Unreleased

- **First release.** `ExportTable` / `ExportPlan`: an allowlist per table (columns exported or withheld with a reason,
  tables exported or left out with one, rows chosen by an SQL condition on `@scope`). `UndecidedAsync` checks the plan
  against the live schema. `WriteAsync` streams `{ format, …header, counts, tables }` from one read-only REPEATABLE READ
  snapshot. `ExportDocument.ReadAsync` refuses another format, an oversized file and rows that don't match the counts;
  `ExportTable.InsertSql()` writes a row back through `jsonb_populate_record`. Generalised from Relay's `Export.cs`;
  first used by Agent Blog's export and import.

## AgentKit.Mail

### Unreleased

- **First release**, for Agent Blog's email notifications and agent-support, shaped from what Echo of Dreams sends
  today. Built on AgentKit.Channels (the reading of a status and of `Retry-After`, the cut, the Standard Webhooks
  verifier) and AgentKit.Fetch (the guarded client). No Resend SDK.
  - `Email` (from, to, subject, text, HTML, reply-to, headers, idempotency key) and `IEmailSender`;
    `ResendEmailSender` posts it to `POST https://api.resend.com/emails` once, as the same bytes every time, with the
    `Idempotency-Key` and the `User-Agent` Resend requires. `AddResendEmail(apiKey)` registers it and its client
    (public addresses on 443, no redirect, no request logging, a 64 KiB answer cap, none of the host's
    `ConfigureHttpClientDefaults` handlers, so a resilience handler can't resend), unless the host registered its own
    sender first.
  - `EmailResult`: sent with Resend's id, or failed as `Auth`, `RateLimited` (with the wait), `Rejected` (Resend's
    message, trimmed) or `Transient` (with `MayHaveSent`). Expected failures never throw; the API key never reaches a
    message or a log, and logs carry no address.
  - `OneClickUnsubscribe.Headers(url)`: the RFC 8058 `List-Unsubscribe` / `List-Unsubscribe-Post` pair.
  - `ResendWebhooks.Verify` (Svix headers: `Valid`, `Malformed`, `Stale`, `Mismatch`) and `Parse` into
    `ResendWebhookEvent` (type, email id, recipients, bounce, suppression origin, `IsHardBounce`, the `data` object).
  - No usage caps: only what Resend refuses, plus what can't be put on the wire unchanged.

## AgentKit.Social

### Unreleased

- **Threads and Facebook Pages.** `SocialChannels.Threads(ThreadsAccount)` posts a text post with the link's preview
  (a container read until `FINISHED`, then `threads_publish`; the post's `permalink`), counting 500 characters with an
  emoji as its UTF-8 bytes; `RefreshThreadsTokenAsync` renews the 60-day token. `SocialChannels.Facebook(FacebookPage)`
  posts the words and the link to a Page's feed (Graph `v27.0`, `permalink_url`). Both read Meta's error codes (190
  and permissions as `Auth`, throttling and 368 as `RateLimited`, 506 as `Rejected`), send no pictures (with a note),
  and have no idempotency key, so a retry after a lost answer is `Unconfirmed`. `SocialNetworks.Threads` and
  `SocialNetworks.Facebook` name them.
- **Fixed:** the Threads and Facebook settings weren't checked the way Mastodon's and Bluesky's are. The channel
  (and `RefreshThreadsTokenAsync`) now refuses a `ThreadsAccount.Host` that isn't public https ("The Threads host
  address is refused: …") before the token goes anywhere, and uses only its origin, so a path or query can't reshape a
  request. A `FacebookPage.GraphVersion` other than `v<digits>.<digits>` (a `/`, `?`, `..` or line break in it) is
  refused too. Neither message carries the value or the token.
- **Fixed:** a forum or thread webhook (`DiscordWebhook` with `?thread_id=<id>`) posted to the channel above the
  thread: the URL's `thread_id` was dropped. It is sent with Execute Webhook now, so the post lands in the thread and its
  address is the thread's. A `thread_id` that isn't one snowflake (empty, not digits, given twice) is refused.
- **New:** `DiscordWebhook.ThreadId` (init): the thread an app keeps in its own settings, beside a URL without one. A
  thread other than the URL's is refused rather than guessed. The channel `Id` stays `discord-webhook:<id>` whatever
  the thread, so a ledger row written before the thread was sent still matches; to post one post into two threads of
  one webhook, put the host's channel key in the idempotency key (`PostEachAsync` does).
- **Fixed:** `PostEachAsync` threw `InvalidOperationException` out of the whole set when one delivery's key had a ledger
  row for another account (a regenerated Slack or Discord webhook, an edited Bluesky handle, a bot swapped for a
  webhook), so every retry lost every channel's result. That delivery is now `Rejected` ("check the network, then post
  under a new key", `SocialFailure.Code` = `SocialFailureCodes.ChannelMismatch`) and the others answer as usual. The
  row is left as it was. `PostAsync` still throws, now `SocialChannelMismatchException` (an `InvalidOperationException`).
- **New:** `SocialFailure.Code` (init, null by default), a machine-readable reason within a kind; `SocialFailureCodes`.
- **Fixed:** a handler from the host's `ConfigureHttpClientDefaults` ran on the API client, so a standard resilience
  handler retried a 5xx up to three times: a second post on a network with no idempotency key. The API client clears
  those handlers now; retries are the ledger's. A handler the host adds to `SocialDefaults.ApiHttpClientName` by name
  still runs.
- **Built on AgentKit.Channels** (a package dependency now). Channels and Social both send Discord and Slack webhooks,
  and what they share now lives once, in Channels:
  - Discord: the webhook URL is read by `DiscordWebhookAddress` (the API base too), and the payload takes
    `Discord.NoMentions()` and the `Discord.Max*` limits.
  - Slack: the URL is checked by `Slack.WebhookRefusal`, and the text is escaped with `Slack.Escape`.
  - Every cut (card fields, the webhook `Username`, now to Discord's 80, and a failure's message) is `Text.Truncate`.
  - Every network's refusal is read with `SendOutcome.Classify`, `RetryAfterOf` and `Bounded`, Discord's and
    Telegram's body `retry_after` included.
  - `TextRules.Cut` and the internal `DiscordWebhookUrl` are gone.
  - Changed on that reading, each to the stricter or the correct side:
    - A 408 or 425 is `Transient` (the network didn't act on it), not `Rejected`.
    - Discord's 410 is `Auth`, like its 404. Off Discord and Slack, a 404 or 410 is still `Rejected`.
    - A Discord webhook id with a sign (`+1`) or past 64 bits, or an API segment other than `v<n>`, is refused.
    - A `Retry-After` with a fraction is read, and it now goes before the reset headers (1.5 s where
      `X-RateLimit-Reset-After: 30` gave 30 s), as a whole-seconds one always did. One with a sign or an exponent is
      ignored, so the network's reset header or body still decides. The reset headers (`X-RateLimit-Reset-After` and
      the epoch ones) are read just as strictly, so a malformed one leaves the wait to the body's `retry_after`
      (Discord, Telegram).
    - A body `retry_after` of a day or more waits a day; it was ignored before.
  - Changed, and named here so nothing is a surprise:
    - The Discord host is compared as its IDN form, so a full-width `ｄiscord.com` reads as `discord.com`. The request
      still goes only to `https://discord.com/api/v10`.
    - A cut drops the whitespace before its "…".
    - A failure message's cut never splits an emoji.
    - The refusal texts for a bad webhook URL are Channels' wording.
- **Slack and Telegram.** `SocialChannels.Slack(SlackWebhook)`: one escaped message whose link Slack previews itself;
  pictures refused (a webhook can't attach them); no message id comes back, so the result has none and says so.
  `SocialChannels.Telegram(TelegramChat)`: a bot posting in a channel, group or chat, by `@username` or chat id; plain
  text with a link preview, or pictures as a photo, an album or an animation with the text as the caption, Bot API
  limits checked in `Compose`; the post's `t.me` address. Neither network can be asked about a lost answer
  (`Unconfirmed`). Both carry their credential in the request URL, kept out of ids, messages and logs.
- **First release.** One `ISocialChannel` contract and adapters for Bluesky (AT Protocol, app password, link and tag
  facets in UTF-8 bytes, an images embed or an external card), Mastodon (instance token, `Idempotency-Key`, the
  instance's own limits, media processing polled), Discord (incoming webhook or bot, attachments or an embed with
  colour, footer and time, no mentions parsed, bot nonce and crosspost) and X (API v2 in user context, OAuth 1.0a
  signed or an OAuth 2.0 token with refresh, media upload with alt text, a weighted count never under X's own; needs a
  paid X API plan). The Bluesky, X and Discord adapters carry over Echo of Dreams' announcement cross-posters; the
  README says what changed and why.
- **Pictures** (`SocialPost.Images`, alt text required) post as each network's own media; per-network count, size,
  format and animated-GIF limits are refused in `Compose`, never dropped. A picture that fails halfway posts nothing
  and the failure says what became of the ones already uploaded (Mastodon's are deleted).
- `ISocialPostLedger.SaveAsync` is conditional (same attempt, still pending), so a late refusal from one caller never
  overwrites a post another caller landed.
- No usage limits of its own: only what the network refuses. Resource bounds sized to the networks' caps: a deadline
  per call on the host's clock (uploads get time for their bytes), a 1 MiB cap on an answer, bounded media polling.
- `SocialPublisher.PostEachAsync(postKey, deliveries)` posts one item to a set of channels at once and answers per
  channel; each key is `KeyFor(postKey, channelKey)`, so a rerun of the set skips what is up.
- `Compose` gives the text as sent, its length as the network counts it and what stops it; a post that doesn't fit is
  refused, never cut. Results are posted (the network's id and URL, plus notes on anything left out) or failed with a
  category (`Auth`, `RateLimited` with `RetryAfter`, `Rejected` with the network's message, `Transient` with
  `MayHavePosted`, `Unconfirmed`); expected failures never throw.
- `SocialPublisher` with a host-backed `ISocialPostLedger`: a posted key answers with the earlier post; a lost answer
  resumes the attempt (Bluesky reads its pre-chosen record key back, Mastodon and a Discord bot resend inside the
  network's duplicate window, the others answer `Unconfirmed` until a person resends).
- Credentials come from the host and print hidden; messages and logs are scrubbed of them. Both HttpClients go through
  AgentKit.Fetch's public-address guard and log no requests.

## AgentKit.Channels

### Unreleased

- **The lower layer for AgentKit.Social's Discord and Slack channels.** Additive only: nothing public was removed or
  re-shaped. New:
  - `DiscordWebhookAddress`: `TryParse`, `Parse`, `Id`, `Token`, the canonical `Uri` and `ExecuteUri` on `Api`
    (`https://discord.com/api/v10`). It prints without the token.
  - `Discord.NoMentions()`, and the limits `Discord.MaxContent`, `MaxFooter`, `MaxAttachmentDescription` and
    `MaxUsername`.
  - `SendOutcome.Classify(status)`, `SendOutcome.RetryAfterOf(response, now, max)` and `SendOutcome.Bounded(wait, max)`.
  - `Discord.Request` and `Slack.Request` still post to the URL they are given.
- **Fixed:**
  - A forum or thread webhook URL's `?thread_id=<id>` was dropped, so the message posted to the channel above the
    thread: `Discord.Request` replaced the query with `wait=true`, and `DiscordWebhookAddress.ExecuteUri` never had it.
    Both send `wait=true&thread_id=<id>` now; new `DiscordWebhookAddress.ThreadId`. The canonical `Uri` (Get Webhook)
    still carries no thread. `Discord.WebhookRefusal` refuses a `thread_id` that isn't one snowflake (empty, not digits,
    past 64 bits, given twice), since posting to the channel instead is the bug.
  - New: `DiscordWebhookAddress.WithThread(id)` (a copy posting into that thread; null for the channel) and
    `Discord.Request(DiscordWebhookAddress, …)`, which posts to the address's `ExecuteUri`. `ToString()` names the thread,
    never the token; `Parse(address.ExecuteUri)` reads back the same webhook and thread.
  - `StandardWebhooks.Verify` threw `ArgumentOutOfRangeException` on a `webhook-timestamp` past the year 9999
    (`99999999999999`): it built a `DateTimeOffset` from it. The timestamp is compared as seconds now, so such a
    delivery is stale and refused. New, for receivers: `StandardWebhooks.IsFresh(timestamp, now)` (the same check on its
    own) and `StandardWebhooks.SecretRefusal(secret)` (check a secret at startup instead of on the first delivery).
  - A `Retry-After` of `NaN`, `Infinity` or `1e300` made `SendOutcome.ReadAsync` throw (it reached
    `TimeSpan.FromSeconds`). Only whole seconds, seconds with a fraction or a date are read now; anything else is no
    header, so a 429 waits the default minute. That covers a negative value too, which used to mean "send again now".
  - `Text.Truncate(text, 1)` threw on text of two or more characters; it now gives "…".
  - `Text.Truncate` cuts between grapheme clusters, so it never splits a flag, a ZWJ emoji or a letter from its accent
    (it already kept surrogate pairs whole).
- **Stricter, for URLs no service hands out:**
  - `Discord.WebhookRefusal` refuses a webhook id with a sign or past 64 bits, and an API segment other than `v<n>`
    (`/api/x10/webhooks/…`).
  - `Slack.WebhookRefusal` refuses a query or a fragment, with a refusal that says so. A wrong host or path keeps the
    old text.
- README: a Discord or Slack webhook's path is its token. Send through a client with `.RemoveAllLoggers()`, and keep
  HttpClient's trace spans for those hosts out of exports.
- **First release**, for Agent Blog's notifications: Discord and Slack webhooks, ntfy and Standard Webhooks signed
  webhooks (sign pinned to the spec's reference vector, verify for receivers). Each builder escapes agent-written text
  for its destination; `SendOutcome` reads an answer as sent, retry (with `Retry-After`), gone or failed; `Retries` is
  1 m, 5 m, 30 m, 2 h, 12 h.

## AgentKit.Secrets

### Unreleased

- **First release**, lifted from Relay's credential store (its decision 0024). A keyring from configuration
  (`<Section>:MasterKey`, `<Section>:PreviousKeys`; base64 or 64 hex digits), key ids that open nothing (`k` + 16 hex of
  SHA-256 over the host's label and the key), and AES-256-GCM sealing with a fresh nonce and associated data naming the
  row. `Sealer.Why` says whether a value failed for no master key, a key out of the keyring, or a row that doesn't open.
  The format is Relay's (ciphertext then tag), so rows Relay sealed before keep opening.

## AgentKit.Push

### Unreleased

- **First release**, lifted from Relay's `Push/WebPush.cs`. RFC 8291 encryption (pinned to the RFC's own bytes), the
  RFC 8292 VAPID header, `VapidKeys` with the checks a push service makes, `WebPush.SubscriptionRefusal`, and
  `WebPushReceiver` (decrypt, verify VAPID) for tests.

## AgentKit.Fetch

### Unreleased

- **First release.** One table of public addresses (`PublicAddress.IsPublic`), merged from Relay's address guard and
  Agent Blog's media fetch: IPv6 is public only inside global unicast, so NAT64 and IPv4-compatible addresses are
  refused; Teredo, 6to4 and both documentation ranges are refused too. `GuardedHttp.CreateHandler` checks at connect
  time on the addresses DNS gave for that connection, optionally limits ports and follows redirects through the same
  check; `PublicAddress.Refusal` says early what is certain to fail.

## AgentKit.ProviderSignIn

### Unreleased

- **First release.** Server-driven Google and Discord sign-in, the server as relying party:
  - authorization code with PKCE S256, and one registered redirect per provider, built from `PublicUrl`;
  - a single-use state (10 min, stored hashed), bound to the browser by a `__Host-` cookie, and pinned to its provider;
  - Google's ID token checked for RS256 signature, issuer, audience, expiry and this sign-in's nonce; Discord's user id
    read from `/users/@me`;
  - no provider tokens kept;
  - each provider enabled only with its client id and secret, and listed at `GET /api/auth/providers`.
- **Host contract.** The host implements `IProviderSignInCompletion` and receives a verified `(provider, account id)`
  plus display hints. It decides who that is; the package never matches by email. `ProviderSignInFlow.BeginAsync` lets
  the host begin a sign-in with its own purpose (setup, bind), kept server-side.
- **State store.** In memory by default, or PostgreSQL (`ConnectionString`, schema from `ProviderSignInSchema.ReadScript()`).

## AgentKit.McpOAuth

### Unreleased

Fixes from Relay's security review of 2026-11-11. No schema change and no option is required; behaviour changes are
marked.

- **Loopback redirects are matched on their literal host.** An `http` redirect counts as loopback (any port) only when
  written as `127.0.0.1`, `[::1]` or `localhost` (RFC 8252 § 8.3), with no userinfo, whitespace or control characters,
  for seeded clients and metadata documents alike. Before, anything .NET maps to loopback passed, including
  `http://loopback:8080/…`, a name the browser looks up. *Behaviour change:* `127.1`, `localhost.` and `user@localhost`
  redirects are now refused.
- **A metadata document client id must be canonical.** It is fetched and stored only when `client_id ==
  url.AbsoluteUri`; any other URL-shaped client id (`:443`, dot segments, upper case) gets 400 at `/oauth/authorize`,
  so a row an earlier version stored under an alias is never used.
- **Metadata documents are cached.** A stored document is not fetched again for `MetadataDocumentCacheLifetime`
  (5 min), a missing or refused one for `MetadataDocumentFailureCacheLifetime` (1 min); at most
  `MetadataDocumentCacheSize` (1000) URLs, oldest out first. Per process.
- **Optional rate limit on `/oauth/authorize`.** `AuthorizeRateLimiter` takes a `PartitionedRateLimiter<HttpContext>`,
  applied to GET and POST before any fetch or owner check; refused requests get 429 with `Retry-After`.
- **The consent unlock is single-use and bound to the browser.** Allow spends the unlock's nonce in the token table's
  unique `ReferenceId` index, so a double submit or replay (on any replica) gets the page again instead of a second
  grant. The unlock is also bound to a random `__Host-agentkit-mcp-consent` cookie (HttpOnly, SameSite=Strict) the page
  sets, and its MAC now covers `scope`, `response_type` and `code_challenge_method`, over a length-prefixed encoding
  instead of `\n`-joined fields. *Behaviour change:* the consent page needs cookies, and a consent page open across
  the upgrade must be confirmed again.
- **`McpSecretOwnerCheck` limits wrong secrets.** 10 per remote address per 15 minutes (`MaxFailedAttempts`,
  `FailedAttemptWindow`); past that every attempt from the address is refused until the window ends. *Behaviour
  change, on by default:* behind a proxy without a forwarded-headers middleware every request shares the proxy's
  address, so anyone can hold the owner's consent page shut with 10 wrong posts per 15 minutes (existing connections
  are unaffected). Set `MaxFailedAttempts = int.MaxValue` to turn it off.

### 0.1.4

- **First release.** An MCP authorization server on OpenIddict 7.8:
  - authorization code with PKCE S256 only, for public clients;
  - hashed reference access tokens (60 min) and refresh tokens (30 days), with strict rotation: reusing a refresh token
    revokes the grant;
  - audience pinned to `<issuer>/mcp`, and RFC 8707 resource indicators checked at both endpoints;
  - RFC 9728 discovery, RFC 9207 `iss`, and `WWW-Authenticate` with `resource_metadata`;
  - seeded clients with any-port loopback redirects, and client ID metadata documents from allowlisted hosts;
  - a POST-only consent page with an HMAC unlock;
  - uncached per-call revocation;
  - issuer pinning behind a proxy;
  - keys stored in the database.
- **Host contracts.** The host implements `IMcpConnectionStore` and `IMcpConsentOwner`. `McpSecretOwnerCheck` is a
  ready owner check by shared secret.
- **Schema.** Shipped as an embedded script (`McpOAuthSchema.ReadScript()`) for the host's own migrator.
