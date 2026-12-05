# AgentKit.Storage

Presigned URLs for an S3-compatible bucket (AWS S3, Cloudflare R2, Tigris and Railway buckets, MinIO), on the BCL with
no AWS SDK. AWS Signature Version 4 in its query-string form, with a PUT that signs `Content-Length` and `Content-Type`,
which the SDK's presigner can't do: the bucket then takes exactly the size and type the server agreed to, or refuses the
upload. Lifted from Echo of Dreams' `SigV4QueryPresigner` and the code around its calls in `BucketStorageBase`, with
the virtual-hosted helpers from Relay's and Agent Blog's copies.

```csharp
var bucket = S3BucketOptions.FromVariables(Environment.GetEnvironmentVariable)   // AWS_* (a Railway bucket's set)
    ?? throw new InvalidOperationException("Uploads are off: set AWS_S3_BUCKET_NAME, AWS_ENDPOINT_URL, …");
var presigner = new S3Presigner(bucket, timeProvider);                // TimeProvider optional, System by default

// Upload: the client PUTs exactly `size` bytes of exactly `type`, sending put.Headers as given.
PresignedRequest put = presigner.PresignPut(key, "image/png", size, TimeSpan.FromMinutes(15));

// Download as a file, never shown inline, for ten minutes.
PresignedRequest get = presigner.PresignGet(key, TimeSpan.FromMinutes(10),
    new S3GetOptions { ResponseContentDisposition = "attachment" });

// Anything else (DELETE, HEAD, another signed header).
PresignedRequest delete = presigner.Presign("DELETE", key, TimeSpan.FromMinutes(1));
```

`S3BucketOptions` can be built by hand (`Endpoint`, `Bucket`, `Region`, `AccessKeyId`, `SecretAccessKey`, `UrlStyle`),
and `FromVariables` takes the host's own names (`new S3BucketVariables("MEDIA_BUCKET", …)`). `presigner.Origin` is where
every URL points, for a page's Content-Security-Policy. `SigV4QueryPresigner` is the clock-free primitive underneath.

## What it holds to

- **The PUT signs the size and the type.** Signed headers `content-length;content-type;host`, payload
  `UNSIGNED-PAYLOAD`. The store recomputes the signature from the headers the request carries, so a body of another
  length or another type is refused (S3 answers 403 `SignatureDoesNotMatch`). `put.Headers` is what the client sends
  as given (`Content-Type`, and the checksum when one is signed); its HTTP stack sets `Host` and `Content-Length` (a
  browser from the body). `S3PutOptions.ChecksumSha256` also signs `x-amz-checksum-sha256`, so a store that checks it
  stores only those bytes.
- **A GET can sign the response.** `response-content-disposition` and `response-content-type` are signed query
  parameters: the link's holder can't drop or change them. `attachment` makes a browser save the file instead of
  showing it on the bucket's origin.
- **The window is exact.** Every URL is signed at the whole second the `TimeProvider` reads (`X-Amz-Date` has no
  fraction), and `ExpiresAt` is that second plus the window: the URL's real end. A window is whole seconds, 1 s to
  7 days; a fraction is refused, never cut. (The AWS SDK's presigner writes `X-Amz-Expires` from its clock-skew
  corrected now, so ten minutes read 599, 601 or 630 seconds: Echo of Dreams' 2026-11-29 finding, and the reason it
  signs its GETs by hand too.)
- **The endpoint's scheme and port are the URL's.** An `http` endpoint signs `http`, an `https` one `https`; a
  non-default port is part of the signed host. Plain `http` stays allowed on purpose: Echo of Dreams' local s3-mock
  (`http://localhost:5097`) and a local MinIO run on it. Path-style (`/bucket/key`, the default) or virtual-hosted
  (`bucket.host/key`).
- **Signed exactly as Echo of Dreams signs.** Header values are trimmed and otherwise signed as given (a run of spaces
  inside a value stays a run), so every URL is byte-for-byte what EoD's signer gives for the same inputs.
- **What can't sign a working URL is refused up front**, with a message that names the field: an endpoint with a path,
  query or user info (a path would otherwise be dropped silently), an empty bucket, one with a `/`, or one named `.` or
  `..`; a region or access key with a `/` or a space, an empty secret, a virtual-hosted bucket that is no host name or
  an endpoint that is an IP; a key that is empty, past S3's 1,024 UTF-8 bytes, or has a `.` or `..` segment (clients
  rewrite those before sending); a PUT of no bytes; a content type, response override, query parameter or signed
  header value holding a control character anywhere (checked before trimming, so a leading or trailing line break or
  tab is refused, never signed away); a signed header name that is not an RFC 7230 token (a space, `:`, `;` or line
  break in it), or two names that differ only by case.
- **Secrets stay out.** The package logs nothing. `S3BucketOptions.ToString()` prints `***` for the secret and the
  endpoint without its user info or query, and `PresignedRequest.ToString()` leaves out the URL's query, so neither the
  signature nor the credential reaches a log line through them. No refusal's message carries the secret, the key, or
  the value (or header name) it refused. A presigned URL is a bearer credential until it expires: don't log `Url`.
- **Signing reads no network** and is thread-safe: one `S3Presigner` per bucket for the process.

## Stores

| Store | What differs |
| --- | --- |
| AWS S3 | The reference. `Region` is the bucket's region; `auto` doesn't sign for AWS. Virtual-hosted is AWS's own style. |
| Cloudflare R2 | `Region` = `auto`. No presigned POST at all (presigned GET, HEAD, PUT, DELETE only), which is why a browser upload to R2 is this package's PUT. The endpoint is the S3 API host `https://<account>.r2.cloudflarestorage.com`, never a public bucket domain. Echo of Dreams uploads to R2 path-style with this PUT. R2 also refuses the SDK's streaming (chunked) payload signing, which a presigned URL never uses. |
| Tigris / Railway buckets | `Region` = `auto`. Echo of Dreams signs path-style against its Tigris endpoint in production; Relay records Railway's buckets as virtual-hosted. Tigris also has presigned POST, which this package doesn't build. |
| MinIO | Path-style is the safe default (a virtual-hosted bucket needs MinIO's domain setting and DNS for it). Not exercised by this package's consumers yet. |
| Echo of Dreams' `.claude/tools/s3-mock` | Verifies no signature: a PUT of another length, a changed override or an expired URL is accepted locally. Use it for the flow, never to prove a refusal. An `http` endpoint, so URLs are `http`. |

What was verified where: the signatures are pinned offline against AWS's published example and Echo of Dreams' PUT
vector (below). That a store refuses a length mismatch, and which stores check `x-amz-checksum-sha256`, is SigV4's and
S3's documented behaviour: this package's tests don't reach a store. Echo of Dreams' R2 plan
(`MEDIA_RATING_AND_HOSTING.md`, delivery step 1 "Probe") names exactly that probe (exact size 200; ±1 byte, another
type, expired → 403), but no recorded result was found there or in Relay's `docs/`; none exists for Tigris or MinIO.
Relay's decision 0022 treats an ignored checksum as possible on some buckets.

## Tests

`tests/AgentKit.Storage.Tests` needs no network and no database. It pins:

- AWS's published presigned-URL example (S3 API reference, "Authenticating Requests: Using Query Parameters", the
  `examplebucket` / `test.txt` GET), through the virtual-hosted `S3Presigner` and through the primitive.
- Echo of Dreams' R2 upload PUT (`7d8f1790…`), computed there by an independent implementation that reproduces AWS's
  example; another length or type signs differently.
- A path-style attachment GET of a key with an `é` on Tigris at 14:37:21 (`0bb5c838…`), the URL Echo of Dreams' own
  signer gives for the same inputs.
- The whole-second signing moment, the exact `ExpiresAt`, the window's bounds, the scheme and port, the overrides'
  encoding and order, the checksum, every refused input, and that no secret or signature is printed.

AWS's general SigV4 test suite (published on GitHub) was not consulted for this release; AWS's IAM signing guide shows
its query-string example with no signature value, so the S3 example above is the one published query-string vector in
hand. Echo of Dreams' `PresignedUrlWindowAndSchemeTests`, which compares GET
signatures with the AWS SDK's own presigner, stays in Echo of Dreams after it moves over and keeps pinning the package
from there: this package takes no SDK dependency, not even in its tests.

## Where the copies differed, and what the package kept

| | Echo of Dreams | Relay / Agent Blog (identical) | AgentKit.Storage |
| --- | --- | --- | --- |
| Query order | sorted by the encoded name | sorted by the raw name | EoD's (SigV4's rule; the same order for every name either uses) |
| An extra `X-Amz-*` parameter | refused, any case | refused only when it collides exactly | EoD's |
| Virtual-hosted | no (path-style only) | `KeyUri`, `VirtualHostedOrigin`, the DNS-name and no-IP checks | Relay's |
| Signed header value | trimmed | trimmed | trimmed, byte for byte EoD (inner runs of spaces kept); a control character anywhere refused, checked before trimming |
| Signed header name | trimmed, lower-cased; a case duplicate silently overwrites | the same | trimmed, lower-cased, an RFC 7230 token; a case duplicate refused |
| Window | a `TimeSpan` of whole seconds from a whole-second now | an `expiresAt`, rounded up to whole seconds from an unrounded now | EoD's |
| Clock | `DateTime.UtcNow` | `TimeProvider` | `TimeProvider` |
| PUT checksum | none | `x-amz-checksum-sha256`, always | optional (`S3PutOptions.ChecksumSha256`) |
| Headers returned for the client | `Content-Type` | `Content-Type`, `Content-Length`, checksum | `Content-Type` (+ checksum); `Content-Length` is signed and set by the client's stack |
| Endpoint with a path | dropped silently | dropped silently (a non-http(s) scheme refused) | refused |
| Key checks | not empty | none | not empty, at most 1,024 bytes, no `.`/`..` segment |
| Bucket name | not empty | path-style: not empty; virtual-hosted: a host name | not empty, no `/`, not `.` or `..`; virtual-hosted: a host name |

## Stays out

- **Presigned POST policies.** Echo of Dreams signs those by hand in two places (`BucketStorageBase.BuildPresignedPost`
  and Support's `S3SupportObjectStore.CreatePostPolicy`); R2 has none. A later version can take them when a second
  product needs them.
- **Talking to the bucket.** No HTTP client, no HEAD, copy or list: a host keeps its SDK or its own `HttpClient` and
  signs with this package.

## Moving a consumer over

Each consumer references `AgentKit.Storage` (exact version pin, auditor first) and deletes its copy of
`SigV4QueryPresigner` with its tests (their cases live here).

**Echo of Dreams** (`server/EchoOfDreams.Core/Services/`):
- `BucketStorageBase`: build one `S3Presigner` in the constructor from the resolved `BucketConnection`
  (`Endpoint = new Uri(connection.Endpoint.TrimEnd('/'))`, `UrlStyle = Path`, the region as resolved), with an
  injected `TimeProvider`. `GeneratePresignedUrlAsync` becomes `PresignGet(key, ttl, new S3GetOptions {
  ResponseContentDisposition = … })` or `PresignPut`; `BuildPresignedPut` returns `(put.Url, put.Headers,
  put.ExpiresAt.UtcDateTime)`. `SigningNow` and `ExpirySeconds` go: the package does both. The URLs are byte-for-byte
  what EoD signs today, for every input EoD's signer accepted and the package still accepts. What the package
  refuses that EoD signed: a content type or override with a control character (a leading or trailing line break or
  tab included), a key with a `.`/`..` segment, and an endpoint variable with a path, which now throws at start instead
  of being dropped. The staff ticket door (`AdminAPI/.../AdminTicketsEndpoints.cs`, the upload-url handler) checks only
  that the content type isn't blank, so a control character there now throws out of the ticket issue instead of
  signing a header the client can't send: check it at the door first and answer 400, or it surfaces as a 500.
- `BucketTarget` / `BucketConnection` stay: they name EoD's two buckets and their capability flags. `Resolve` can call
  `S3BucketOptions.FromVariables` with an `S3BucketVariables` per target.
- `SupportAPI/Storage/S3SupportObjectStore.PresignDownloadAsync` still signs through the SDK's `GetPreSignedURL`, the
  path `BucketStorageBase` left on 2026-11-29: being the same SDK call, its links should read 599 or 601 seconds under
  clock skew as the gallery's did (inferred, not observed on Support), and the `ExpiresAt`
  it states is an unrounded now plus the TTL, not the URL's end. Move it to `PresignGet` with both overrides
  (`ContentDispositionFor(fileName)` and the inline-safe type). `CreatePostPolicy` in the same file states its expiry
  from an unrounded now while the policy's `expiration` is written to the second: cut `now` to the second as
  `BucketStorageBase.SigningNow` does.
- Tests: `SigV4QueryPresignerTests` is deleted (its cases are here). `PresignedUrlWindowAndSchemeTests` and
  `GalleryAttachmentDownloadUrlTests` stay: they pin the storage services' URLs, now signed by the package.
  `AGet_SignsAsTheSdkDoes_ForTheSameMomentAndWindow` calls `SigV4QueryPresigner.Presign` directly: switch its `using`
  to `AgentKit.Storage` (same signature).

**Relay** (`server/Relay.Server/Storage/`) and **Agent Blog** (`server/AgentBlog.Server/Storage/`):
- Delete `SigV4QueryPresigner.cs`. `BucketSettings` keeps its configuration section and quotas and builds an
  `S3BucketOptions` (`UrlStyle` from `url_style`); its DNS-name and IP checks are now the package's validation.
- `Bucket.Upload` becomes `PresignPut(key, contentType, size, window, new S3PutOptions { ChecksumSha256 = sha256 })`,
  with `window` the whole seconds to `expiresAt`. `PresignedRequest.Headers` no longer carries `Content-Length`:
  `WriteAsync` already sets it from the body; a browser client sets it from the body too. `ExpiresAt` is now the URL's
  real end (a whole second), not the `expiresAt` passed in.
- `Download`, `ReadAsync` and `DeleteAsync` become `PresignGet(…, new S3GetOptions { ResponseContentDisposition =
  "attachment" })`, `PresignGet` and `Presign("DELETE", …)`.
- Relay's REUSE.md row for the presigner becomes a package row.
