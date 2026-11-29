using System.Net;

namespace AgentKit.Fal;

/// <summary>
/// The one rule for moving fal's fixed address onto a local mock: accepted is an absolute http or https address with no
/// user info (an empty one included) whose host is an IP LITERAL in 127.0.0.0/8, exactly ::1, or ::ffff:127.0.0.0/104.
/// Refused: any name, <c>localhost</c> included (a name goes through the resolver and the hosts file, which can answer any
/// address); 0.0.0.0 and [::]; the deprecated IPv4-compatible forms ([::127.0.0.1]) and NAT64 ([64:ff9b::7f00:1]); any
/// address with a zone id. The answer is scheme, host, port and path, ending in a slash; a query and a fragment are
/// dropped.
/// </summary>
public static class LoopbackAddress
{
    /// <summary>Why an address was refused, in words.</summary>
    public const string Rule = "only an http(s) address on a 127.x or ::1 IP literal (no host name, not even localhost, and no user info) is accepted";

    /// <summary>Reads <paramref name="text"/> by the rule above.</summary>
    public static bool TryParse(string? text, out Uri address)
    {
        address = null!;
        if (string.IsNullOrWhiteSpace(text) || !Uri.TryCreate(text.Trim(), UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https")
            || uri.UserInfo.Length > 0 || uri.GetLeftPart(UriPartial.Authority).Contains('@', StringComparison.Ordinal)
            || !IsLoopbackIpLiteral(uri))
            return false;
        var kept = uri.GetComponents(UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped);
        address = new Uri(kept.EndsWith('/') ? kept : kept + "/");
        return true;
    }

    /// <summary>Whether the address's host is a loopback IP literal by the rule above.</summary>
    public static bool IsLoopbackIpLiteral(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        switch (uri.HostNameType)
        {
            case UriHostNameType.IPv4:
                return IPAddress.TryParse(uri.Host, out var v4) && v4.GetAddressBytes()[0] == 127;
            case UriHostNameType.IPv6:
                var host = uri.IdnHost.Trim('[', ']');
                if (host.Contains('%', StringComparison.Ordinal) || uri.OriginalString.Contains("%25", StringComparison.Ordinal)
                    || !IPAddress.TryParse(host, out var v6) || v6.ScopeId != 0) return false;
                if (v6.Equals(IPAddress.IPv6Loopback)) return true;
                return v6.IsIPv4MappedToIPv6 && v6.MapToIPv4().GetAddressBytes()[0] == 127;
            default:
                return false;
        }
    }
}
