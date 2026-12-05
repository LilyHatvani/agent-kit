using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace AgentKit.Storage;

/// <summary>
/// AWS Signature Version 4 for a presigned URL, the query-string form
/// (https://docs.aws.amazon.com/AmazonS3/latest/API/sigv4-query-string-auth.html). Built by hand because an SDK presigner
/// cannot sign <c>Content-Length</c>. Every header named in <c>signedHeaders</c> is part of the signature: a request that
/// sends a different value for any of them is refused by the bucket. Pure and clock-free (the caller passes the moment),
/// so it is pinned by AWS's own published example. Lifted from Echo of Dreams' <c>SigV4QueryPresigner</c>, with Relay's
/// virtual-hosted helpers.
///
/// <para>This is the low-level primitive, for a method or a signed header <see cref="S3Presigner"/> doesn't name (a
/// DELETE, a HEAD). A host normally uses <see cref="S3Presigner"/>.</para>
/// </summary>
public static class SigV4QueryPresigner
{
    private const string Algorithm = "AWS4-HMAC-SHA256";

    /// <summary>The payload hash a presigned URL signs: the body is not part of the signature.</summary>
    public const string UnsignedPayload = "UNSIGNED-PAYLOAD";

    /// <summary>The longest window SigV4 allows a presigned URL: 7 days, in seconds.</summary>
    public const int MaxExpiresSeconds = 604_800;

    /// <summary>
    /// The presigned URL for <paramref name="method"/> on <paramref name="canonicalUri"/> (already path-encoded, starting
    /// with <c>/</c>) at <paramref name="origin"/>, whose scheme it keeps (an <c>http</c> endpoint signs <c>http</c>, an
    /// <c>https</c> one <c>https</c>). <paramref name="signedHeaders"/> must not name <c>host</c>: it is always signed,
    /// from <paramref name="origin"/>'s host and port (the port only when it isn't the scheme's default). Header names are
    /// case-insensitive RFC 7230 tokens, trimmed; two names that differ only by case are refused. Values are signed
    /// trimmed, exactly as Echo of Dreams signs them, and a value holding a control character anywhere (a leading or
    /// trailing line break or tab included) is refused. <paramref name="query"/> is extra query parameters, part of the signature like
    /// every other (S3's <c>response-content-disposition</c>: the holder can't change it); it must not name an
    /// <c>X-Amz-</c> parameter. The URL lives exactly <paramref name="expiresSeconds"/> from <paramref name="nowUtc"/>'s
    /// whole second (<c>X-Amz-Date</c> carries no fraction), so a caller that states the expiry passes a whole-second
    /// <paramref name="nowUtc"/>.
    /// </summary>
    /// <returns>The URL, with <c>X-Amz-Signature</c> last. It is a bearer credential: never log it.</returns>
    public static string Presign(
        string method, Uri origin, string canonicalUri, string region, string service,
        string accessKey, string secretKey, DateTime nowUtc, int expiresSeconds,
        IReadOnlyDictionary<string, string> signedHeaders, IReadOnlyDictionary<string, string>? query = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(method);
        ArgumentNullException.ThrowIfNull(origin);
        ArgumentNullException.ThrowIfNull(canonicalUri);
        ArgumentException.ThrowIfNullOrWhiteSpace(region);
        ArgumentException.ThrowIfNullOrWhiteSpace(service);
        ArgumentException.ThrowIfNullOrWhiteSpace(accessKey);
        ArgumentException.ThrowIfNullOrEmpty(secretKey);
        ArgumentNullException.ThrowIfNull(signedHeaders);
        // The timestamp is written with a literal 'Z': a local or unspecified time would sign a moment hours away from the
        // one the bucket checks the expiry against.
        if (nowUtc.Kind != DateTimeKind.Utc)
            throw new ArgumentException("The signing time must be UTC.", nameof(nowUtc));
        if (!canonicalUri.StartsWith('/'))
            throw new ArgumentException("The canonical URI starts with '/'.", nameof(canonicalUri));
        if (expiresSeconds is < 1 or > MaxExpiresSeconds)
            throw new ArgumentOutOfRangeException(nameof(expiresSeconds), "SigV4 presigned URLs live 1 s to 7 days.");

        var amzDate = nowUtc.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        var dateStamp = nowUtc.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        var scope = $"{dateStamp}/{region}/{service}/aws4_request";

        // Host as the client sends it: with the port only when it isn't the scheme's default.
        var host = origin.IsDefaultPort ? origin.Host : $"{origin.Host}:{origin.Port}";
        var headers = new SortedDictionary<string, string>(StringComparer.Ordinal) { ["host"] = host };
        foreach (var (name, value) in signedHeaders)
        {
            // The name is never echoed into a message when it is refused: it is the caller's input and may be anything.
            var lower = (name ?? "").Trim().ToLowerInvariant();
            if (!IsToken(lower) || (name ?? "").Any(char.IsControl))
                throw new ArgumentException("A signed header's name is not an HTTP token (RFC 7230).", nameof(signedHeaders));
            if (lower == "host")
                throw new ArgumentException("host is always signed from the origin; don't pass it.", nameof(signedHeaders));
            if (headers.ContainsKey(lower))
                throw new ArgumentException($"The signed header {lower} is named twice (names are case-insensitive).", nameof(signedHeaders));
            headers[lower] = CanonicalHeaderValue(lower, value);
        }
        var signedHeaderList = string.Join(';', headers.Keys);

        var parameters = new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["X-Amz-Algorithm"] = Algorithm,
            ["X-Amz-Credential"] = $"{accessKey}/{scope}",
            ["X-Amz-Date"] = amzDate,
            ["X-Amz-Expires"] = expiresSeconds.ToString(CultureInfo.InvariantCulture),
            ["X-Amz-SignedHeaders"] = signedHeaderList,
        };
        foreach (var (name, value) in query ?? new Dictionary<string, string>())
        {
            if (name.StartsWith("X-Amz-", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("The X-Amz- parameters are the signer's own; don't pass them.", nameof(query));
            parameters[name] = value;
        }
        // SigV4 sorts the parameters by their encoded names, byte order.
        var canonicalQuery = string.Join('&', parameters
            .Select(kv => (Name: UriEncode(kv.Key), Value: UriEncode(kv.Value)))
            .OrderBy(p => p.Name, StringComparer.Ordinal)
            .Select(p => $"{p.Name}={p.Value}"));

        var canonicalRequest = string.Join('\n',
            method,
            canonicalUri,
            canonicalQuery,
            string.Concat(headers.Select(kv => $"{kv.Key}:{kv.Value}\n")),
            signedHeaderList,
            UnsignedPayload);

        var stringToSign = string.Join('\n',
            Algorithm,
            amzDate,
            scope,
            Hex(SHA256.HashData(Encoding.UTF8.GetBytes(canonicalRequest))));

        var kDate = Hmac(Encoding.UTF8.GetBytes("AWS4" + secretKey), dateStamp);
        var kRegion = Hmac(kDate, region);
        var kService = Hmac(kRegion, service);
        var kSigning = Hmac(kService, "aws4_request");
        var signature = Hex(Hmac(kSigning, stringToSign));

        var authority = origin.GetLeftPart(UriPartial.Authority);
        return $"{authority}{canonicalUri}?{canonicalQuery}&X-Amz-Signature={signature}";
    }

    /// <summary>
    /// SigV4's URI encoding: every byte except the unreserved set <c>A-Z a-z 0-9 - . _ ~</c> is <c>%XX</c> (uppercase
    /// hex), <c>/</c> included, so this is for query names and values and for single path segments.
    /// </summary>
    public static string UriEncode(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var builder = new StringBuilder(value.Length);
        foreach (var b in Encoding.UTF8.GetBytes(value))
        {
            var c = (char)b;
            if (c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '.' or '_' or '~')
                builder.Append(c);
            else
                builder.Append('%').Append(b.ToString("X2", CultureInfo.InvariantCulture));
        }
        return builder.ToString();
    }

    /// <summary>A path-style canonical URI: <c>/{bucket}/{key}</c>, each segment encoded on its own.</summary>
    public static string PathStyleUri(string bucket, string key) => "/" + UriEncode(bucket) + KeyUri(key);

    /// <summary>A virtual-hosted canonical URI: <c>/{key}</c>, each segment encoded on its own (the bucket is in the host).</summary>
    public static string KeyUri(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return "/" + string.Join('/', key.Split('/').Select(UriEncode));
    }

    /// <summary>
    /// The virtual-hosted origin of <paramref name="bucket"/> at <paramref name="endpoint"/>: the same scheme and port, the
    /// host <c>{bucket}.{endpoint host}</c>.
    /// </summary>
    public static Uri VirtualHostedOrigin(Uri endpoint, string bucket)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentException.ThrowIfNullOrWhiteSpace(bucket);
        return new UriBuilder(endpoint.Scheme, $"{bucket}.{endpoint.Host}", endpoint.IsDefaultPort ? -1 : endpoint.Port).Uri;
    }

    /// <summary>
    /// A signed header's value as Echo of Dreams signs it: trimmed, inner spaces kept as given. A control character
    /// anywhere in the value as passed, checked before trimming (a line break would end the header, and a trimmed one
    /// would be signed but sent otherwise), is refused. The message names the header, never the value.
    /// </summary>
    private static string CanonicalHeaderValue(string name, string value)
    {
        if (value is null)
            throw new ArgumentException($"The signed header {name} has no value.", nameof(value));
        if (value.Any(char.IsControl))
            throw new ArgumentException($"The signed header {name} holds a control character.", nameof(value));
        return value.Trim();
    }

    /// <summary>An RFC 7230 token: one or more of <c>!#$%&amp;'*+-.^_`|~</c>, digits and ASCII letters.</summary>
    private static bool IsToken(string name) =>
        name.Length > 0 && name.All(c => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9'
            or '!' or '#' or '$' or '%' or '&' or '\'' or '*' or '+' or '-' or '.' or '^' or '_' or '`' or '|' or '~');

    private static byte[] Hmac(byte[] key, string data) => HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(data));

    private static string Hex(byte[] bytes) => Convert.ToHexString(bytes).ToLowerInvariant();
}
