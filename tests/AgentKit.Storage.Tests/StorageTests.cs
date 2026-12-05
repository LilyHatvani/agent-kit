using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using AgentKit.Storage;

namespace AgentKit.Storage.Tests;

/// <summary>A clock that reads one moment.</summary>
internal sealed class FixedClock(DateTimeOffset now) : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => now;
}

/// <summary>
/// Pinned against oracles outside this code: AWS's published presigned-URL example
/// (https://docs.aws.amazon.com/AmazonS3/latest/API/sigv4-query-string-auth.html, "An example"), which is virtual-hosted,
/// and the upload PUT Echo of Dreams pinned from an independent implementation that reproduces that example. A wrong
/// canonical form fails here, not at the bucket.
/// </summary>
public sealed class SignatureVectorTests
{
    private const string AwsExampleUrl =
        "https://examplebucket.s3.amazonaws.com/test.txt" +
        "?X-Amz-Algorithm=AWS4-HMAC-SHA256" +
        "&X-Amz-Credential=AKIAIOSFODNN7EXAMPLE%2F20130524%2Fus-east-1%2Fs3%2Faws4_request" +
        "&X-Amz-Date=20130524T000000Z&X-Amz-Expires=86400&X-Amz-SignedHeaders=host" +
        "&X-Amz-Signature=aeeed9bbccd4d02ee5c0109b86d86835f995330da4c265957d157751f604d404";

    private const string EodUploadUrl =
        "https://acct.r2.cloudflarestorage.com/eodprivate/incoming/7/0/0123456789abcdef0123456789abcdef" +
        "?X-Amz-Algorithm=AWS4-HMAC-SHA256" +
        "&X-Amz-Credential=AKIDEXAMPLE%2F20261009%2Fauto%2Fs3%2Faws4_request" +
        "&X-Amz-Date=20261009T120000Z&X-Amz-Expires=900" +
        "&X-Amz-SignedHeaders=content-length%3Bcontent-type%3Bhost" +
        "&X-Amz-Signature=7d8f179065bd5e633a534eb4441531c11e84abf511261dd38844a0fe78044a40";

    internal static S3Presigner EodR2(DateTimeOffset? now = null) => new(new S3BucketOptions
    {
        Endpoint = new Uri("https://acct.r2.cloudflarestorage.com"),
        Bucket = "eodprivate",
        Region = "auto",
        AccessKeyId = "AKIDEXAMPLE",
        SecretAccessKey = "SECRETEXAMPLE",
    }, new FixedClock(now ?? new DateTimeOffset(2026, 10, 9, 12, 0, 0, TimeSpan.Zero)));

    internal const string EodKey = "incoming/7/0/0123456789abcdef0123456789abcdef";

    [Fact]
    public void Aws_published_example_is_what_a_virtual_hosted_GET_signs()
    {
        var presigner = new S3Presigner(new S3BucketOptions
        {
            Endpoint = new Uri("https://s3.amazonaws.com"),
            Bucket = "examplebucket",
            Region = "us-east-1",
            AccessKeyId = "AKIAIOSFODNN7EXAMPLE",
            SecretAccessKey = "wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY",
            UrlStyle = S3UrlStyle.VirtualHosted,
        }, new FixedClock(new DateTimeOffset(2013, 5, 24, 0, 0, 0, TimeSpan.Zero)));

        var get = presigner.PresignGet("test.txt", TimeSpan.FromDays(1));

        Assert.Equal(AwsExampleUrl, get.Url);
        Assert.Equal("GET", get.Method);
        Assert.Empty(get.Headers);
        Assert.Equal(new DateTimeOffset(2013, 5, 25, 0, 0, 0, TimeSpan.Zero), get.ExpiresAt);
        Assert.Equal("https://examplebucket.s3.amazonaws.com", presigner.Origin);
    }

    [Fact]
    public void Aws_published_example_from_the_low_level_primitive()
    {
        var url = SigV4QueryPresigner.Presign(
            "GET", new Uri("https://examplebucket.s3.amazonaws.com"), "/test.txt", "us-east-1", "s3",
            "AKIAIOSFODNN7EXAMPLE", "wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY",
            new DateTime(2013, 5, 24, 0, 0, 0, DateTimeKind.Utc), 86400, new Dictionary<string, string>());

        Assert.Equal(AwsExampleUrl, url);
    }

    [Fact]
    public void An_upload_PUT_signs_the_length_the_type_and_the_host_to_EoDs_pinned_signature()
    {
        var put = EodR2().PresignPut(EodKey, "image/png", 1_048_576, TimeSpan.FromMinutes(15));

        Assert.Equal(EodUploadUrl, put.Url);
        Assert.Equal("PUT", put.Method);
        Assert.Equal(new Dictionary<string, string> { ["Content-Type"] = "image/png" }, put.Headers);
        Assert.Equal(new DateTimeOffset(2026, 10, 9, 12, 15, 0, TimeSpan.Zero), put.ExpiresAt);
        Assert.Equal("https://acct.r2.cloudflarestorage.com", EodR2().Origin);
    }

    [Fact]
    public void Another_length_or_type_signs_differently_so_the_bucket_refuses_a_body_of_another_size()
    {
        // The store recomputes the signature from the Content-Length and Content-Type the request carries: a body of
        // another size (or another type) makes a different canonical request, whose signature is not this one.
        var signed = EodR2().PresignPut(EodKey, "image/png", 1_048_576, TimeSpan.FromMinutes(15)).Url;

        Assert.NotEqual(Signature(signed), Signature(EodR2().PresignPut(EodKey, "image/png", 1_048_575, TimeSpan.FromMinutes(15)).Url));
        Assert.NotEqual(Signature(signed), Signature(EodR2().PresignPut(EodKey, "image/png", 1_048_577, TimeSpan.FromMinutes(15)).Url));
        Assert.NotEqual(Signature(signed), Signature(EodR2().PresignPut(EodKey, "image/jpeg", 1_048_576, TimeSpan.FromMinutes(15)).Url));
    }

    [Fact]
    public void Header_names_are_case_insensitive_and_values_signed_trimmed_as_EoD_signs_them()
    {
        Assert.Equal(EodUploadUrl, LowLevelPut(new Dictionary<string, string> { ["Content-Type"] = "  image/png ", [" CONTENT-LENGTH"] = "1048576" }));

        // Trim only, byte for byte Echo of Dreams: a run of spaces inside a value is signed as given, not collapsed.
        Assert.NotEqual(
            Signature(LowLevelPut(new Dictionary<string, string> { ["content-type"] = "text/plain; charset=utf-8" })),
            Signature(LowLevelPut(new Dictionary<string, string> { ["content-type"] = "text/plain;   charset=utf-8" })));
    }

    [Fact]
    public void A_path_style_attachment_GET_of_a_non_ascii_key_at_a_mid_day_second_matches_EoDs_signer()
    {
        // The expected URL is what Echo of Dreams' own SigV4QueryPresigner gives for these inputs, computed once outside
        // this repository (by an independent implementation that reproduces both vectors above; a harness around EoD's
        // copy is kept beside it): path-style Tigris, a key with an é, 14:37:21, ten minutes, as an attachment.
        var presigner = new S3Presigner(new S3BucketOptions
        {
            Endpoint = new Uri("https://fly.storage.tigris.dev"),
            Bucket = "tigris-bucket",
            Region = "auto",
            AccessKeyId = "AKIDEXAMPLE",
            SecretAccessKey = "SECRETEXAMPLE",
        }, new FixedClock(new DateTimeOffset(2026, 11, 29, 14, 37, 21, TimeSpan.Zero)));

        var get = presigner.PresignGet("galleries/7/42/0123456789abcdef0123456789abcdef_café-1.png", TimeSpan.FromMinutes(10),
            new S3GetOptions { ResponseContentDisposition = "attachment" });

        Assert.Equal(
            "https://fly.storage.tigris.dev/tigris-bucket/galleries/7/42/0123456789abcdef0123456789abcdef_caf%C3%A9-1.png" +
            "?X-Amz-Algorithm=AWS4-HMAC-SHA256" +
            "&X-Amz-Credential=AKIDEXAMPLE%2F20261129%2Fauto%2Fs3%2Faws4_request" +
            "&X-Amz-Date=20261129T143721Z&X-Amz-Expires=600&X-Amz-SignedHeaders=host" +
            "&response-content-disposition=attachment" +
            "&X-Amz-Signature=0bb5c83837e57b8a71ecdbf28b1dfe052999a73a913378832bd10636e3834c43",
            get.Url);
        Assert.Equal(new DateTimeOffset(2026, 11, 29, 14, 47, 21, TimeSpan.Zero), get.ExpiresAt);
    }

    internal static string LowLevelPut(IReadOnlyDictionary<string, string> headers) => SigV4QueryPresigner.Presign(
        "PUT", new Uri("https://acct.r2.cloudflarestorage.com"), "/eodprivate/" + EodKey, "auto", "s3",
        "AKIDEXAMPLE", "SECRETEXAMPLE", new DateTime(2026, 10, 9, 12, 0, 0, DateTimeKind.Utc), 900, headers);

    [Fact]
    public void Host_is_always_signed_from_the_origin_and_cant_be_passed_in()
    {
        Assert.Throws<ArgumentException>(() => EodR2().Presign("PUT", EodKey, TimeSpan.FromMinutes(1),
            new Dictionary<string, string> { ["Host"] = "elsewhere.example" }));
    }

    [Fact]
    public void The_signers_own_query_parameters_cant_be_passed_in()
    {
        Assert.Throws<ArgumentException>(() => EodR2().Presign("GET", EodKey, TimeSpan.FromMinutes(1), null,
            new Dictionary<string, string> { ["x-amz-expires"] = "604800" }));
    }

    [Fact]
    public void A_path_style_uri_encodes_each_segment_and_keeps_the_slashes_between_them()
    {
        Assert.Equal("/eodprivate/img/a%20b/%C3%A9~_.-", SigV4QueryPresigner.PathStyleUri("eodprivate", "img/a b/é~_.-"));
        Assert.Equal("/img/a%20b/%C3%A9~_.-", SigV4QueryPresigner.KeyUri("img/a b/é~_.-"));
    }

    internal static string Signature(string url) => Param(url, "X-Amz-Signature");

    internal static string Param(string url, string name)
    {
        var query = url[(url.IndexOf('?', StringComparison.Ordinal) + 1)..];
        foreach (var pair in query.Split('&'))
        {
            var eq = pair.IndexOf('=', StringComparison.Ordinal);
            if (Uri.UnescapeDataString(pair[..eq]) == name) return Uri.UnescapeDataString(pair[(eq + 1)..]);
        }
        throw new Xunit.Sdk.XunitException($"{name} is missing from the URL.");
    }
}

/// <summary>What the host-facing API adds around the signature: the window, the scheme, the overrides, the checksum.</summary>
public sealed class PresignerTests
{
    [Fact]
    public void A_URL_is_signed_at_the_whole_second_and_ends_exactly_the_window_after_it()
    {
        // 12:00:00.750 signs as 12:00:00 (X-Amz-Date has no fraction): the stated end is the URL's real end.
        var put = SignatureVectorTests.EodR2(new DateTimeOffset(2026, 10, 9, 12, 0, 0, 750, TimeSpan.Zero))
            .PresignPut(SignatureVectorTests.EodKey, "image/png", 1_048_576, TimeSpan.FromMinutes(15));

        Assert.Equal("20261009T120000Z", SignatureVectorTests.Param(put.Url, "X-Amz-Date"));
        Assert.Equal("900", SignatureVectorTests.Param(put.Url, "X-Amz-Expires"));
        Assert.Equal(new DateTimeOffset(2026, 10, 9, 12, 15, 0, TimeSpan.Zero), put.ExpiresAt);
    }

    [Fact]
    public void An_attachment_download_signs_its_disposition_for_ten_minutes()
    {
        var presigner = SignatureVectorTests.EodR2();
        var key = "img/4d2a0e9c-7b1f-4c3a-9e8d-1f2a3b4c5d6e/original";

        var attachment = presigner.PresignGet(key, TimeSpan.FromMinutes(10), new S3GetOptions { ResponseContentDisposition = "attachment" });
        var plain = presigner.PresignGet(key, TimeSpan.FromMinutes(10));

        Assert.Equal("attachment", SignatureVectorTests.Param(attachment.Url, "response-content-disposition"));
        Assert.Equal("600", SignatureVectorTests.Param(attachment.Url, "X-Amz-Expires"));
        Assert.StartsWith($"https://acct.r2.cloudflarestorage.com/eodprivate/{key}?", attachment.Url, StringComparison.Ordinal);
        Assert.DoesNotContain("response-content-disposition", plain.Url, StringComparison.Ordinal);
        // The override is part of the signature: dropping it from the URL leaves a signature that no longer matches.
        Assert.NotEqual(SignatureVectorTests.Signature(plain.Url), SignatureVectorTests.Signature(attachment.Url));
        Assert.Equal(new DateTimeOffset(2026, 10, 9, 12, 10, 0, TimeSpan.Zero), attachment.ExpiresAt);
    }

    [Fact]
    public void Both_response_overrides_are_encoded_and_sorted_into_the_query()
    {
        var get = SignatureVectorTests.EodR2().PresignGet("support/1/file", TimeSpan.FromMinutes(5), new S3GetOptions
        {
            ResponseContentDisposition = "attachment; filename=\"résumé.pdf\"",
            ResponseContentType = "application/octet-stream",
        });

        var query = get.Url[(get.Url.IndexOf('?', StringComparison.Ordinal) + 1)..];
        var names = query.Split('&').Select(p => p[..p.IndexOf('=', StringComparison.Ordinal)]).ToList();
        Assert.Equal(names.Where(n => n != "X-Amz-Signature").Order(StringComparer.Ordinal), names.Where(n => n != "X-Amz-Signature"));
        Assert.Equal("X-Amz-Signature", names[^1]);
        Assert.Contains("response-content-disposition=attachment%3B%20filename%3D%22r%C3%A9sum%C3%A9.pdf%22", query, StringComparison.Ordinal);
        Assert.Equal("application/octet-stream", SignatureVectorTests.Param(get.Url, "response-content-type"));
    }

    [Theory]
    [InlineData("http://localhost:5097", "http://localhost:5097/private-bucket/k?")]
    [InlineData("http://127.0.0.1:9000", "http://127.0.0.1:9000/private-bucket/k?")]
    [InlineData("https://fly.storage.tigris.dev", "https://fly.storage.tigris.dev/private-bucket/k?")]
    [InlineData("https://fly.storage.tigris.dev:443", "https://fly.storage.tigris.dev/private-bucket/k?")]
    public void A_URL_keeps_the_endpoints_scheme_and_port(string endpoint, string prefix)
    {
        var presigner = Bucket(endpoint, "private-bucket");

        Assert.StartsWith(prefix, presigner.PresignGet("k", TimeSpan.FromMinutes(1)).Url, StringComparison.Ordinal);
        Assert.StartsWith(prefix, presigner.PresignPut("k", "image/png", 10, TimeSpan.FromMinutes(1)).Url, StringComparison.Ordinal);
    }

    [Fact]
    public void A_non_default_port_is_part_of_the_signed_host()
    {
        var one = Bucket("http://127.0.0.1:9090", "b").PresignGet("k", TimeSpan.FromMinutes(1)).Url;
        var other = Bucket("http://127.0.0.1:9091", "b").PresignGet("k", TimeSpan.FromMinutes(1)).Url;

        Assert.NotEqual(SignatureVectorTests.Signature(one), SignatureVectorTests.Signature(other));
    }

    [Fact]
    public void A_virtual_hosted_bucket_is_in_the_host_and_keeps_the_endpoints_port()
    {
        var presigner = Bucket("http://storage.example.test:9000", "media", S3UrlStyle.VirtualHosted);

        Assert.Equal("http://media.storage.example.test:9000", presigner.Origin);
        Assert.StartsWith("http://media.storage.example.test:9000/a/b?", presigner.PresignGet("a/b", TimeSpan.FromMinutes(1)).Url, StringComparison.Ordinal);
    }

    [Fact]
    public void A_signed_checksum_is_in_the_signature_and_in_the_headers_to_send()
    {
        var bytes = Encoding.UTF8.GetBytes("hello");
        var sha = SHA256.HashData(bytes);
        var presigner = SignatureVectorTests.EodR2();

        var put = presigner.PresignPut("k", "text/plain", bytes.Length, TimeSpan.FromMinutes(5), new S3PutOptions { ChecksumSha256 = sha });
        var other = presigner.PresignPut("k", "text/plain", bytes.Length, TimeSpan.FromMinutes(5),
            new S3PutOptions { ChecksumSha256 = SHA256.HashData(Encoding.UTF8.GetBytes("world")) });

        Assert.Equal("content-length;content-type;host;x-amz-checksum-sha256", SignatureVectorTests.Param(put.Url, "X-Amz-SignedHeaders"));
        Assert.Equal(Convert.ToBase64String(sha), put.Headers["x-amz-checksum-sha256"]);
        Assert.Equal("text/plain", put.Headers["Content-Type"]);
        Assert.NotEqual(SignatureVectorTests.Signature(put.Url), SignatureVectorTests.Signature(other.Url));
    }

    [Fact]
    public void Another_method_is_signed_through_the_general_presign()
    {
        var delete = SignatureVectorTests.EodR2().Presign("delete", "k", TimeSpan.FromMinutes(1));

        Assert.Equal("DELETE", delete.Method);
        Assert.NotEqual(
            SignatureVectorTests.Signature(delete.Url),
            SignatureVectorTests.Signature(SignatureVectorTests.EodR2().PresignGet("k", TimeSpan.FromMinutes(1)).Url));
    }

    internal static S3Presigner Bucket(string endpoint, string bucket, S3UrlStyle style = S3UrlStyle.Path) => new(new S3BucketOptions
    {
        Endpoint = new Uri(endpoint),
        Bucket = bucket,
        Region = "auto",
        AccessKeyId = "AKIDEXAMPLE",
        SecretAccessKey = "SECRETEXAMPLE",
        UrlStyle = style,
    }, new FixedClock(new DateTimeOffset(2026, 10, 9, 12, 0, 0, TimeSpan.Zero)));
}

/// <summary>The window's bounds and every input that couldn't sign a working URL.</summary>
public sealed class ValidationTests
{
    private const string Secret = "SECRETEXAMPLE-do-not-print";

    [Theory]
    [InlineData(1)]
    [InlineData(604_800)]
    public void A_window_of_one_second_to_seven_days_signs(int seconds)
    {
        var get = SignatureVectorTests.EodR2().PresignGet("k", TimeSpan.FromSeconds(seconds));

        Assert.Equal(seconds.ToString(CultureInfo.InvariantCulture), SignatureVectorTests.Param(get.Url, "X-Amz-Expires"));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(604_801)]
    public void A_window_outside_SigV4s_range_is_refused(int seconds)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => SignatureVectorTests.EodR2().PresignGet("k", TimeSpan.FromSeconds(seconds)));
        Assert.Throws<ArgumentOutOfRangeException>(() => SignatureVectorTests.EodR2().PresignPut("k", "image/png", 1, TimeSpan.FromSeconds(seconds)));
    }

    [Fact]
    public void A_window_with_a_fraction_of_a_second_is_refused_never_cut()
    {
        Assert.Throws<ArgumentException>(() => SignatureVectorTests.EodR2().PresignGet("k", TimeSpan.FromMilliseconds(600_500)));
    }

    [Theory]
    [InlineData(DateTimeKind.Local)]
    [InlineData(DateTimeKind.Unspecified)]
    public void The_low_level_signer_refuses_a_time_that_isnt_UTC(DateTimeKind kind)
    {
        Assert.Throws<ArgumentException>(() => SigV4QueryPresigner.Presign(
            "PUT", new Uri("https://acct.r2.cloudflarestorage.com"), "/b/k", "auto", "s3",
            "a", "s", new DateTime(2026, 10, 9, 12, 0, 0, kind), 900, new Dictionary<string, string>()));
    }

    [Theory]
    [InlineData("")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("a/../b")]
    [InlineData("a/./b")]
    public void A_key_the_URL_cant_carry_unchanged_is_refused(string key)
    {
        Assert.ThrowsAny<ArgumentException>(() => SignatureVectorTests.EodR2().PresignGet(key, TimeSpan.FromMinutes(1)));
    }

    [Fact]
    public void A_key_past_S3s_1024_bytes_is_refused_and_one_at_it_signs()
    {
        var presigner = SignatureVectorTests.EodR2();

        presigner.PresignGet(new string('é', 512), TimeSpan.FromMinutes(1));   // 1,024 UTF-8 bytes
        Assert.Throws<ArgumentException>(() => presigner.PresignGet(new string('é', 512) + "x", TimeSpan.FromMinutes(1)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void A_PUT_of_no_bytes_is_refused(long length)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => SignatureVectorTests.EodR2().PresignPut("k", "image/png", length, TimeSpan.FromMinutes(1)));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("image/png\r\nx-amz-acl: public-read")]
    public void A_PUT_content_type_that_is_empty_or_holds_a_line_break_is_refused(string contentType)
    {
        Assert.ThrowsAny<ArgumentException>(() => SignatureVectorTests.EodR2().PresignPut("k", contentType, 1, TimeSpan.FromMinutes(1)));
    }

    [Fact]
    public void A_response_override_with_a_line_break_is_refused()
    {
        Assert.Throws<ArgumentException>(() => SignatureVectorTests.EodR2().PresignGet("k", TimeSpan.FromMinutes(1),
            new S3GetOptions { ResponseContentDisposition = "attachment\r\nSet-Cookie: a=b" }));
        Assert.Throws<ArgumentException>(() => SignatureVectorTests.EodR2().PresignGet("k", TimeSpan.FromMinutes(1),
            new S3GetOptions { ResponseContentType = "text/html\n" }));
    }

    [Fact]
    public void A_checksum_that_isnt_32_bytes_is_refused()
    {
        Assert.Throws<ArgumentException>(() => SignatureVectorTests.EodR2().PresignPut("k", "image/png", 1, TimeSpan.FromMinutes(1),
            new S3PutOptions { ChecksumSha256 = new byte[31] }));
    }

    public static TheoryData<string, string, string, string, S3UrlStyle> BadConnections => new()
    {
        { "https://acct.r2.cloudflarestorage.com/prefix", "b", "auto", "AKID", S3UrlStyle.Path },        // a path would be dropped
        { "https://acct.r2.cloudflarestorage.com/?x=1", "b", "auto", "AKID", S3UrlStyle.Path },
        { "https://user:pw@acct.r2.cloudflarestorage.com", "b", "auto", "AKID", S3UrlStyle.Path },
        { "ftp://acct.r2.cloudflarestorage.com", "b", "auto", "AKID", S3UrlStyle.Path },
        { "https://acct.r2.cloudflarestorage.com", "", "auto", "AKID", S3UrlStyle.Path },
        { "https://acct.r2.cloudflarestorage.com", "a/b", "auto", "AKID", S3UrlStyle.Path },
        { "https://acct.r2.cloudflarestorage.com", "b", "", "AKID", S3UrlStyle.Path },
        { "https://acct.r2.cloudflarestorage.com", "b", "us/east", "AKID", S3UrlStyle.Path },
        { "https://acct.r2.cloudflarestorage.com", "b", "auto", "AK/ID", S3UrlStyle.Path },
        { "https://acct.r2.cloudflarestorage.com", "b", "auto", "", S3UrlStyle.Path },
        { "https://storage.example.test", "My_Bucket", "auto", "AKID", S3UrlStyle.VirtualHosted },
        { "https://10.0.0.5:9000", "media", "auto", "AKID", S3UrlStyle.VirtualHosted },
    };

    [Theory]
    [MemberData(nameof(BadConnections))]
    public void A_connection_that_cant_sign_a_working_URL_is_refused_without_naming_the_secret(
        string endpoint, string bucket, string region, string accessKey, S3UrlStyle style)
    {
        var e = Assert.ThrowsAny<ArgumentException>(() => new S3Presigner(new S3BucketOptions
        {
            Endpoint = new Uri(endpoint),
            Bucket = bucket,
            Region = region,
            AccessKeyId = accessKey,
            SecretAccessKey = Secret,
            UrlStyle = style,
        }));
        Assert.DoesNotContain(Secret, e.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void An_empty_secret_is_refused()
    {
        Assert.Throws<ArgumentException>(() => new S3Presigner(new S3BucketOptions
        {
            Endpoint = new Uri("https://acct.r2.cloudflarestorage.com"),
            Bucket = "b",
            Region = "auto",
            AccessKeyId = "AKID",
            SecretAccessKey = "",
        }));
    }

    [Fact]
    public void Neither_the_connection_nor_a_presigned_request_prints_a_secret()
    {
        var options = new S3BucketOptions
        {
            Endpoint = new Uri("https://acct.r2.cloudflarestorage.com"),
            Bucket = "b",
            Region = "auto",
            AccessKeyId = "AKID",
            SecretAccessKey = Secret,
        };
        var put = new S3Presigner(options).PresignPut("k", "image/png", 1, TimeSpan.FromMinutes(1));

        Assert.DoesNotContain(Secret, options.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("X-Amz-Signature", put.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(SignatureVectorTests.Signature(put.Url), put.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void The_connection_never_prints_the_endpoints_user_info()
    {
        // Refused when a presigner is built, but a host may log the options before that (or instead of it).
        var options = new S3BucketOptions
        {
            Endpoint = new Uri("https://storageuser:hunter2pw@acct.r2.cloudflarestorage.com"),
            Bucket = "b",
            Region = "auto",
            AccessKeyId = "AKID",
            SecretAccessKey = Secret,
        };

        var printed = options.ToString();
        Assert.DoesNotContain("storageuser", printed, StringComparison.Ordinal);
        Assert.DoesNotContain("hunter2pw", printed, StringComparison.Ordinal);
        Assert.Contains("acct.r2.cloudflarestorage.com", printed, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(".")]
    [InlineData("..")]
    public void A_path_style_bucket_named_dot_or_dot_dot_is_refused(string bucket)
    {
        Assert.Throws<ArgumentException>(() => PresignerTests.Bucket("https://acct.r2.cloudflarestorage.com", bucket));
    }

    public static TheoryData<string> ControlValues => new()
    {
        "\r\nimage/png", "image/png\r\n", "image/png\n", "\timage/png", "image/png\t", "image/\u0000png", "image/png\u007f",
    };

    [Theory]
    [MemberData(nameof(ControlValues))]
    public void A_signed_header_value_with_a_control_character_anywhere_is_refused_by_the_signer(string value)
    {
        Assert.Throws<ArgumentException>(() => SignatureVectorTests.LowLevelPut(new Dictionary<string, string> { ["content-type"] = value }));
    }

    [Theory]
    [MemberData(nameof(ControlValues))]
    public void A_control_character_anywhere_is_refused_on_every_presigner_entry_point(string value)
    {
        var presigner = SignatureVectorTests.EodR2();
        var minute = TimeSpan.FromMinutes(1);

        Assert.Throws<ArgumentException>(() => presigner.PresignPut("k", value, 1, minute));
        Assert.Throws<ArgumentException>(() => presigner.PresignGet("k", minute, new S3GetOptions { ResponseContentDisposition = value }));
        Assert.Throws<ArgumentException>(() => presigner.PresignGet("k", minute, new S3GetOptions { ResponseContentType = value }));
        Assert.Throws<ArgumentException>(() => presigner.Presign("PUT", "k", minute, new Dictionary<string, string> { ["content-type"] = value }));
        Assert.Throws<ArgumentException>(() => presigner.Presign("GET", "k", minute, null, new Dictionary<string, string> { ["response-content-type"] = value }));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("content type")]
    [InlineData("content:type")]
    [InlineData("content;type")]
    [InlineData("content-type\n")]
    [InlineData("x-a\r\nb")]
    [InlineData("contentétype")]
    [InlineData("(comment)")]
    public void A_signed_header_name_that_is_not_an_HTTP_token_is_refused(string name)
    {
        var headers = new Dictionary<string, string> { [name] = "image/png" };

        Assert.Throws<ArgumentException>(() => SignatureVectorTests.LowLevelPut(headers));
        Assert.Throws<ArgumentException>(() => SignatureVectorTests.EodR2().Presign("PUT", "k", TimeSpan.FromMinutes(1), headers));
    }

    [Fact]
    public void Two_signed_header_names_that_differ_only_by_case_are_refused()
    {
        var headers = new Dictionary<string, string> { ["Content-Type"] = "image/png", ["content-type"] = "image/jpeg" };

        Assert.Throws<ArgumentException>(() => SignatureVectorTests.LowLevelPut(headers));
        Assert.Throws<ArgumentException>(() => SignatureVectorTests.EodR2().Presign("PUT", "k", TimeSpan.FromMinutes(1), headers));
    }

    private const string KeyMark = "KEYMARK7f3a";
    private const string ValueMark = "VALUEMARK9c1e";
    private const string SecretMark = "SECRETMARK4b2d";

    public static TheoryData<string> Refusals => new()
    {
        "dot-dot key", "dot key", "long key", "put type with line break", "disposition with line break",
        "response type with line break", "header value with tab", "header name with space", "header name with colon",
        "case-duplicate names", "host header", "X-Amz query", "query value with line break", "zero length",
        "fractional window", "window too long", "short checksum",
    };

    [Theory]
    [MemberData(nameof(Refusals))]
    public void A_refusals_text_carries_neither_the_key_the_value_nor_the_secret(string refusal)
    {
        var presigner = new S3Presigner(new S3BucketOptions
        {
            Endpoint = new Uri("https://acct.r2.cloudflarestorage.com"),
            Bucket = "b",
            Region = "auto",
            AccessKeyId = "AKID",
            SecretAccessKey = SecretMark,
        }, new FixedClock(new DateTimeOffset(2026, 10, 9, 12, 0, 0, TimeSpan.Zero)));
        var key = $"{KeyMark}/file";
        var minute = TimeSpan.FromMinutes(1);
        Action act = refusal switch
        {
            "dot-dot key" => () => presigner.PresignGet($"{KeyMark}/../x", minute),
            "dot key" => () => presigner.PresignGet($"{KeyMark}/./x", minute),
            "long key" => () => presigner.PresignGet(KeyMark + new string('a', 1100), minute),
            "put type with line break" => () => presigner.PresignPut(key, $"{ValueMark}\r\n", 1, minute),
            "disposition with line break" => () => presigner.PresignGet(key, minute, new S3GetOptions { ResponseContentDisposition = $"{ValueMark}\n" }),
            "response type with line break" => () => presigner.PresignGet(key, minute, new S3GetOptions { ResponseContentType = $"\n{ValueMark}" }),
            "header value with tab" => () => presigner.Presign("PUT", key, minute, new Dictionary<string, string> { ["x-amz-meta-a"] = $"\t{ValueMark}" }),
            "header name with space" => () => presigner.Presign("PUT", key, minute, new Dictionary<string, string> { [$"{ValueMark} x"] = "v" }),
            "header name with colon" => () => presigner.Presign("PUT", key, minute, new Dictionary<string, string> { [$"{ValueMark}:x"] = "v" }),
            "case-duplicate names" => () => presigner.Presign("PUT", key, minute, new Dictionary<string, string> { ["X-Amz-Meta-A"] = ValueMark, ["x-amz-meta-a"] = ValueMark }),
            "host header" => () => presigner.Presign("PUT", key, minute, new Dictionary<string, string> { ["Host"] = $"{ValueMark}.example" }),
            "X-Amz query" => () => presigner.Presign("GET", key, minute, null, new Dictionary<string, string> { ["X-Amz-Expires"] = ValueMark }),
            "query value with line break" => () => presigner.Presign("GET", key, minute, null, new Dictionary<string, string> { ["response-content-language"] = $"{ValueMark}\r\n" }),
            "zero length" => () => presigner.PresignPut(key, "image/png", 0, minute),
            "fractional window" => () => presigner.PresignGet(key, TimeSpan.FromMilliseconds(1500)),
            "window too long" => () => presigner.PresignGet(key, TimeSpan.FromDays(8)),
            "short checksum" => () => presigner.PresignPut(key, "image/png", 1, minute, new S3PutOptions { ChecksumSha256 = new byte[31] }),
            _ => throw new ArgumentOutOfRangeException(nameof(refusal)),
        };

        var text = Assert.ThrowsAny<ArgumentException>(act).ToString();

        Assert.DoesNotContain(KeyMark, text, StringComparison.Ordinal);
        Assert.DoesNotContain(ValueMark, text, StringComparison.Ordinal);
        Assert.DoesNotContain(SecretMark, text, StringComparison.Ordinal);
    }
}

/// <summary>Reading a connection from variables: the AWS_* set a Railway bucket gives, or the host's own names.</summary>
public sealed class VariablesTests
{
    private static Func<string, string?> Lookup(Dictionary<string, string> vars) => name => vars.GetValueOrDefault(name);

    [Fact]
    public void The_AWS_set_reads_trimmed_and_the_region_defaults_to_auto()
    {
        var options = S3BucketOptions.FromVariables(Lookup(new()
        {
            ["AWS_S3_BUCKET_NAME"] = " bucket ",
            ["AWS_ENDPOINT_URL"] = "https://fly.storage.tigris.dev/",
            ["AWS_ACCESS_KEY_ID"] = "tid",
            ["AWS_SECRET_ACCESS_KEY"] = "tsecret",
            ["AWS_DEFAULT_REGION"] = " ",
        }));

        Assert.NotNull(options);
        Assert.Equal("bucket", options.Bucket);
        Assert.Equal("auto", options.Region);
        Assert.Equal("https://fly.storage.tigris.dev", new S3Presigner(options).Origin);
        Assert.DoesNotContain("tsecret", options.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("AWS_S3_BUCKET_NAME")]
    [InlineData("AWS_ENDPOINT_URL")]
    [InlineData("AWS_ACCESS_KEY_ID")]
    [InlineData("AWS_SECRET_ACCESS_KEY")]
    public void A_missing_required_variable_is_storage_off_not_a_crash(string missing)
    {
        var vars = new Dictionary<string, string>
        {
            ["AWS_S3_BUCKET_NAME"] = "bucket",
            ["AWS_ENDPOINT_URL"] = "https://fly.storage.tigris.dev",
            ["AWS_ACCESS_KEY_ID"] = "tid",
            ["AWS_SECRET_ACCESS_KEY"] = "tsecret",
        };
        vars[missing] = "  ";

        Assert.Null(S3BucketOptions.FromVariables(Lookup(vars)));
    }

    [Fact]
    public void A_hosts_own_names_are_read_with_its_region()
    {
        var names = new S3BucketVariables("MEDIA_BUCKET", "MEDIA_ENDPOINT", "MEDIA_KEY", "MEDIA_SECRET", "MEDIA_REGION");
        var options = S3BucketOptions.FromVariables(Lookup(new()
        {
            ["MEDIA_BUCKET"] = "media",
            ["MEDIA_ENDPOINT"] = "https://s3.amazonaws.com",
            ["MEDIA_KEY"] = "AKID",
            ["MEDIA_SECRET"] = "s",
            ["MEDIA_REGION"] = "eu-central-1",
        }), names, S3UrlStyle.VirtualHosted);

        Assert.NotNull(options);
        Assert.Equal("eu-central-1", options.Region);
        Assert.Equal("https://media.s3.amazonaws.com", new S3Presigner(options).Origin);
    }

    [Fact]
    public void A_malformed_endpoint_throws_naming_its_variable()
    {
        var e = Assert.Throws<InvalidOperationException>(() => S3BucketOptions.FromVariables(Lookup(new()
        {
            ["AWS_S3_BUCKET_NAME"] = "bucket",
            ["AWS_ENDPOINT_URL"] = "not a url",
            ["AWS_ACCESS_KEY_ID"] = "tid",
            ["AWS_SECRET_ACCESS_KEY"] = "tsecret",
        })));
        Assert.Contains("AWS_ENDPOINT_URL", e.Message, StringComparison.Ordinal);
    }
}
