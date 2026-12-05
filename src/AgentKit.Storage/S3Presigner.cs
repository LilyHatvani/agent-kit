using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace AgentKit.Storage;

/// <summary>How a request names the bucket: in the path (<c>https://host/bucket/key</c>) or in the host (<c>https://bucket.host/key</c>).</summary>
public enum S3UrlStyle
{
    /// <summary><c>{endpoint}/{bucket}/{key}</c>. Works with every S3-compatible store and any bucket name.</summary>
    Path,

    /// <summary><c>{scheme}://{bucket}.{endpoint host}/{key}</c>. Needs a bucket name that is a host name and an endpoint that is one.</summary>
    VirtualHosted,
}

/// <summary>
/// One bucket's connection: where it is, its name, the signing region and the key pair. Validated when an
/// <see cref="S3Presigner"/> is built from it. Its <see cref="ToString"/> never prints the secret.
/// </summary>
public sealed partial record S3BucketOptions
{
    /// <summary>
    /// The S3 API endpoint, e.g. <c>https://&lt;account&gt;.r2.cloudflarestorage.com</c>, <c>https://fly.storage.tigris.dev</c>,
    /// <c>http://localhost:9000</c>. http or https, no path, query or user info. Its scheme and port are the URLs'.
    /// </summary>
    public required Uri Endpoint { get; init; }

    /// <summary>The bucket name.</summary>
    public required string Bucket { get; init; }

    /// <summary>The signing region: <c>auto</c> for R2 and Tigris, the bucket's region on AWS (<c>us-east-1</c>, …).</summary>
    public required string Region { get; init; }

    /// <summary>The access key id. It appears in every URL (<c>X-Amz-Credential</c>), so it is no secret.</summary>
    public required string AccessKeyId { get; init; }

    /// <summary>The secret access key. Never in a URL, a message or <see cref="ToString"/>.</summary>
    public required string SecretAccessKey { get; init; }

    /// <summary>Path-style (the default) or virtual-hosted.</summary>
    public S3UrlStyle UrlStyle { get; init; } = S3UrlStyle.Path;

    /// <summary>
    /// Never the secret key, nor the endpoint's user info or query (a record's generated ToString would print them into
    /// any log line or exception that shows this): the endpoint is printed as scheme, host, port and path only.
    /// </summary>
    public override string ToString() =>
        $"S3BucketOptions {{ Endpoint = {PrintableEndpoint()}, Bucket = {Bucket}, Region = {Region}, AccessKeyId = {AccessKeyId}, SecretAccessKey = ***, UrlStyle = {UrlStyle} }}";

    private string PrintableEndpoint() => Endpoint switch
    {
        null => "(unset)",
        { IsAbsoluteUri: true } e => $"{e.Scheme}://{e.Authority}{e.AbsolutePath}",
        _ => "(not absolute)",
    };

    /// <summary>
    /// Reads a connection from variables (the process environment in production: <c>Environment.GetEnvironmentVariable</c>).
    /// Null when the bucket, endpoint or either key is missing or blank, so the host can run with storage off and say so.
    /// The region defaults to <c>auto</c> when its variable is blank. Values are trimmed. A malformed endpoint throws.
    /// </summary>
    public static S3BucketOptions? FromVariables(Func<string, string?> lookup, S3BucketVariables? names = null, S3UrlStyle urlStyle = S3UrlStyle.Path)
    {
        ArgumentNullException.ThrowIfNull(lookup);
        names ??= S3BucketVariables.Aws;
        static string? Value(string? v) => string.IsNullOrWhiteSpace(v) ? null : v.Trim();
        var bucket = Value(lookup(names.Bucket));
        var endpoint = Value(lookup(names.Endpoint));
        var accessKey = Value(lookup(names.AccessKeyId));
        var secretKey = Value(lookup(names.SecretAccessKey));
        if (bucket is null || endpoint is null || accessKey is null || secretKey is null)
            return null;
        if (!Uri.TryCreate(endpoint.TrimEnd('/'), UriKind.Absolute, out var uri))
            throw new InvalidOperationException($"{names.Endpoint} must be an absolute http(s) URL.");
        return new S3BucketOptions
        {
            Endpoint = uri,
            Bucket = bucket,
            Region = Value(lookup(names.Region)) ?? "auto",
            AccessKeyId = accessKey,
            SecretAccessKey = secretKey,
            UrlStyle = urlStyle,
        };
    }

    /// <summary>Throws when the connection can't sign a working URL. Messages name the field, never the secret.</summary>
    internal void Validate()
    {
        if (Endpoint is null || !Endpoint.IsAbsoluteUri || Endpoint.Scheme is not ("http" or "https"))
            throw new ArgumentException("The endpoint must be an absolute http(s) URL.", nameof(Endpoint));
        if (Endpoint.UserInfo.Length > 0)
            throw new ArgumentException("The endpoint must not carry user info.", nameof(Endpoint));
        if (Endpoint.AbsolutePath != "/" || Endpoint.Query.Length > 0 || Endpoint.Fragment.Length > 0)
            throw new ArgumentException("The endpoint is an origin only (scheme, host, port): no path, query or fragment.", nameof(Endpoint));
        // "." and ".." would be path segments a client rewrites away (/./key, /../key), so the URL sent isn't the one signed.
        if (string.IsNullOrWhiteSpace(Bucket) || Bucket.Contains('/', StringComparison.Ordinal) || Bucket is "." or "..")
            throw new ArgumentException("The bucket name is empty, '.', '..' or holds a '/'.", nameof(Bucket));
        if (string.IsNullOrWhiteSpace(Region) || Region.Contains('/', StringComparison.Ordinal) || Region.Any(char.IsWhiteSpace))
            throw new ArgumentException("The region is empty or holds a '/' or a space.", nameof(Region));
        if (string.IsNullOrWhiteSpace(AccessKeyId) || AccessKeyId.Contains('/', StringComparison.Ordinal) || AccessKeyId.Any(char.IsWhiteSpace))
            throw new ArgumentException("The access key id is empty or holds a '/' or a space.", nameof(AccessKeyId));
        if (string.IsNullOrEmpty(SecretAccessKey))
            throw new ArgumentException("The secret access key is empty.", nameof(SecretAccessKey));
        if (UrlStyle == S3UrlStyle.VirtualHosted)
        {
            // The bucket becomes part of a host name: a name that is no host label, or an endpoint that is an address,
            // would sign requests to a host no bucket answers at.
            if (!DnsBucketName().IsMatch(Bucket))
                throw new ArgumentException("A virtual-hosted bucket name must be a host name: lower-case letters, digits, '-' and '.'.", nameof(Bucket));
            if (Endpoint.HostNameType is not UriHostNameType.Dns)
                throw new ArgumentException("A virtual-hosted bucket needs an endpoint with a host name, not an IP address.", nameof(Endpoint));
        }
    }

    [GeneratedRegex("^[a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?(\\.[a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?)*$")]
    private static partial Regex DnsBucketName();
}

/// <summary>The names of the variables a connection is read from (<see cref="S3BucketOptions.FromVariables"/>).</summary>
/// <param name="Bucket">The bucket name's variable.</param>
/// <param name="Endpoint">The S3 API endpoint's variable.</param>
/// <param name="AccessKeyId">The access key id's variable.</param>
/// <param name="SecretAccessKey">The secret access key's variable.</param>
/// <param name="Region">The signing region's variable; <c>auto</c> when it is blank.</param>
public sealed record S3BucketVariables(string Bucket, string Endpoint, string AccessKeyId, string SecretAccessKey, string Region)
{
    /// <summary>
    /// <c>AWS_S3_BUCKET_NAME</c>, <c>AWS_ENDPOINT_URL</c>, <c>AWS_ACCESS_KEY_ID</c>, <c>AWS_SECRET_ACCESS_KEY</c>,
    /// <c>AWS_DEFAULT_REGION</c>: the set a Railway bucket gives a service that references it.
    /// </summary>
    public static readonly S3BucketVariables Aws = new(
        "AWS_S3_BUCKET_NAME", "AWS_ENDPOINT_URL", "AWS_ACCESS_KEY_ID", "AWS_SECRET_ACCESS_KEY", "AWS_DEFAULT_REGION");
}

/// <summary>What a presigned GET asks the bucket to answer with (S3's response overrides). Both are signed.</summary>
public sealed record S3GetOptions
{
    /// <summary>
    /// <c>response-content-disposition</c>, e.g. <c>attachment</c>: a browser then saves the object instead of showing it
    /// on the bucket's origin. Signed, so the link's holder can't change it.
    /// </summary>
    public string? ResponseContentDisposition { get; init; }

    /// <summary><c>response-content-type</c>, e.g. <c>application/octet-stream</c> for a type a browser would run.</summary>
    public string? ResponseContentType { get; init; }
}

/// <summary>What else a presigned PUT signs.</summary>
public sealed record S3PutOptions
{
    /// <summary>
    /// The SHA-256 of the body (32 bytes), signed as <c>x-amz-checksum-sha256</c> and returned in
    /// <see cref="PresignedRequest.Headers"/>: a store that checks it stores only those bytes. Not every S3-compatible
    /// store checks it (README, "Stores").
    /// </summary>
    public ReadOnlyMemory<byte>? ChecksumSha256 { get; init; }
}

/// <summary>
/// A presigned request: what a client sends, exactly, for the bucket to accept it. <see cref="Url"/> is a bearer
/// credential until <see cref="ExpiresAt"/>; <see cref="ToString"/> leaves out its query (the signature).
/// </summary>
/// <param name="Method">The HTTP method the URL is signed for.</param>
/// <param name="Url">The presigned URL. Never log it.</param>
/// <param name="Headers">
/// The headers the client must send with exactly these values (a PUT's <c>Content-Type</c>, its checksum). <c>Host</c>
/// and a PUT's <c>Content-Length</c> are signed too: the client's HTTP stack sets them (a browser from the body).
/// </param>
/// <param name="ExpiresAt">When the URL stops working: the whole second it was signed at plus the window asked for.</param>
public sealed record PresignedRequest(string Method, string Url, IReadOnlyDictionary<string, string> Headers, DateTimeOffset ExpiresAt)
{
    /// <summary>The method, the URL without its query, and the expiry: never the signature.</summary>
    public override string ToString()
    {
        var query = Url.IndexOf('?', StringComparison.Ordinal);
        return $"PresignedRequest {{ Method = {Method}, Url = {(query < 0 ? Url : Url[..query])}?…, ExpiresAt = {ExpiresAt:O} }}";
    }
}

/// <summary>
/// Presigned GET and PUT URLs for one bucket. The PUT signs <c>Content-Length</c> and <c>Content-Type</c>: the bucket
/// takes exactly that many bytes of exactly that type at exactly that key, or refuses the request. Every URL is signed at
/// the whole second the clock reads (<c>X-Amz-Date</c> carries no fraction) and lives exactly the window asked for, so
/// <see cref="PresignedRequest.ExpiresAt"/> is the URL's real end. Signing reads nothing from the network and logs
/// nothing. Thread-safe.
/// </summary>
public sealed class S3Presigner
{
    /// <summary>The longest object key S3 allows, in UTF-8 bytes.</summary>
    public const int MaxKeyBytes = 1024;

    private readonly S3BucketOptions _options;
    private readonly TimeProvider _clock;
    private readonly Uri _origin;

    /// <summary>Validates <paramref name="options"/>; <paramref name="clock"/> defaults to <see cref="TimeProvider.System"/>.</summary>
    public S3Presigner(S3BucketOptions options, TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        _options = options;
        _clock = clock ?? TimeProvider.System;
        _origin = options.UrlStyle == S3UrlStyle.VirtualHosted
            ? SigV4QueryPresigner.VirtualHostedOrigin(options.Endpoint, options.Bucket)
            : new Uri(options.Endpoint.GetLeftPart(UriPartial.Authority));
        Origin = _origin.GetLeftPart(UriPartial.Authority);
    }

    /// <summary>
    /// Where every URL points (<c>scheme://host[:port]</c>): the endpoint path-style, the bucket's own host virtual-hosted.
    /// What a page's Content-Security-Policy <c>connect-src</c> / <c>img-src</c> names.
    /// </summary>
    public string Origin { get; }

    /// <summary>The bucket's name.</summary>
    public string Bucket => _options.Bucket;

    /// <summary>A presigned GET of <paramref name="key"/>, valid for <paramref name="expiresIn"/> (whole seconds, 1 s to 7 days).</summary>
    public PresignedRequest PresignGet(string key, TimeSpan expiresIn, S3GetOptions? options = null)
    {
        var query = new Dictionary<string, string>(StringComparer.Ordinal);
        if (options?.ResponseContentDisposition is { } disposition)
            query["response-content-disposition"] = NoControl(disposition, nameof(S3GetOptions.ResponseContentDisposition));
        if (options?.ResponseContentType is { } type)
            query["response-content-type"] = NoControl(type, nameof(S3GetOptions.ResponseContentType));
        return Presign("GET", key, expiresIn, null, query);
    }

    /// <summary>
    /// A presigned PUT of <paramref name="key"/> that signs <c>Content-Length: <paramref name="contentLength"/></c> and
    /// <c>Content-Type: <paramref name="contentType"/></c>, valid for <paramref name="expiresIn"/> (whole seconds, 1 s to
    /// 7 days). The client sends <see cref="PresignedRequest.Headers"/> as given and a body of exactly that length.
    /// </summary>
    public PresignedRequest PresignPut(string key, string contentType, long contentLength, TimeSpan expiresIn, S3PutOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(contentType);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(contentLength);
        NoControl(contentType, nameof(contentType));

        var signed = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["content-length"] = contentLength.ToString(CultureInfo.InvariantCulture),
            ["content-type"] = contentType,
        };
        var send = new Dictionary<string, string>(StringComparer.Ordinal) { ["Content-Type"] = contentType };
        if (options?.ChecksumSha256 is { } sha)
        {
            if (sha.Length != 32)
                throw new ArgumentException("A SHA-256 is 32 bytes.", nameof(options));
            var value = Convert.ToBase64String(sha.Span);
            signed["x-amz-checksum-sha256"] = value;
            send["x-amz-checksum-sha256"] = value;
        }
        var request = Presign("PUT", key, expiresIn, signed);
        return request with { Headers = send };
    }

    /// <summary>
    /// A presigned <paramref name="method"/> (DELETE, HEAD, …) of <paramref name="key"/> with the given signed headers
    /// and query. The returned <see cref="PresignedRequest.Headers"/> are <paramref name="signedHeaders"/> as given.
    /// </summary>
    public PresignedRequest Presign(string method, string key, TimeSpan expiresIn,
        IReadOnlyDictionary<string, string>? signedHeaders = null, IReadOnlyDictionary<string, string>? query = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(method);
        CheckKey(key);
        var seconds = ExpirySeconds(expiresIn);
        var headers = signedHeaders ?? new Dictionary<string, string>();
        // A signed header's name and value are checked by the signer (a token; no control character, before trimming).
        // A query parameter is encoded, but a store reflects S3's response overrides into a header, so neither its name
        // nor its value may hold a control character either. Messages never echo what was refused.
        foreach (var (name, value) in query ?? new Dictionary<string, string>())
        {
            if (name is null || value is null || name.Any(char.IsControl) || value.Any(char.IsControl))
                throw new ArgumentException("A query parameter's name or value is missing or holds a control character.", nameof(query));
        }

        // Cut to the whole second: X-Amz-Date carries no fraction, so the URL's real end is that second plus the window.
        var now = _clock.GetUtcNow().UtcDateTime;
        var signedAt = new DateTime(now.Ticks - now.Ticks % TimeSpan.TicksPerSecond, DateTimeKind.Utc);
        var canonicalUri = _options.UrlStyle == S3UrlStyle.VirtualHosted
            ? SigV4QueryPresigner.KeyUri(key)
            : SigV4QueryPresigner.PathStyleUri(_options.Bucket, key);

        var url = SigV4QueryPresigner.Presign(method.ToUpperInvariant(), _origin, canonicalUri, _options.Region, "s3",
            _options.AccessKeyId, _options.SecretAccessKey, signedAt, seconds, headers, query);
        return new PresignedRequest(method.ToUpperInvariant(), url, headers,
            new DateTimeOffset(signedAt, TimeSpan.Zero).AddSeconds(seconds));
    }

    /// <summary>
    /// A key the URL can carry unchanged: not empty, at most <see cref="MaxKeyBytes"/> UTF-8 bytes, and no <c>.</c> or
    /// <c>..</c> segment (a client normalises those away before sending, and the signature then fails).
    /// </summary>
    private static void CheckKey(string key)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        if (Encoding.UTF8.GetByteCount(key) > MaxKeyBytes)
            throw new ArgumentException($"An object key is at most {MaxKeyBytes} UTF-8 bytes.", nameof(key));
        if (key.Split('/').Any(segment => segment is "." or ".."))
            throw new ArgumentException("An object key can't hold a '.' or '..' segment: clients rewrite it before sending.", nameof(key));
    }

    /// <summary>A URL's window in whole seconds, 1 s to 7 days: a fraction would be cut silently, so it is refused.</summary>
    private static int ExpirySeconds(TimeSpan expiresIn)
    {
        if (expiresIn.Ticks % TimeSpan.TicksPerSecond != 0)
            throw new ArgumentException("A presigned URL's window is whole seconds.", nameof(expiresIn));
        if (expiresIn < TimeSpan.FromSeconds(1) || expiresIn > TimeSpan.FromSeconds(SigV4QueryPresigner.MaxExpiresSeconds))
            throw new ArgumentOutOfRangeException(nameof(expiresIn), "SigV4 presigned URLs live 1 s to 7 days.");
        return (int)(expiresIn.Ticks / TimeSpan.TicksPerSecond);
    }

    private static string NoControl(string value, string name) =>
        value.Any(char.IsControl) ? throw new ArgumentException($"{name} holds a control character.", name) : value;
}
