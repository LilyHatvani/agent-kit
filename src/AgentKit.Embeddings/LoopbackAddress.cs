using System.Net;

namespace AgentKit.Embeddings;

/// <summary>
/// The loopback rule, the same as AgentKit.Fal's public <c>LoopbackAddress.IsLoopbackIpLiteral</c> (an internal copy, so
/// this package depends on nothing; the tests hold the two to the same answers): a host that is an IP LITERAL in
/// 127.0.0.0/8, exactly ::1, or ::ffff:127.0.0.0/104. Refused: any name, <c>localhost</c> included (a name goes through
/// the resolver and the hosts file, which can answer any address); 0.0.0.0 and [::]; the deprecated IPv4-compatible forms
/// ([::127.0.0.1]) and NAT64 ([64:ff9b::7f00:1]); any address with a zone id.
/// </summary>
internal static class LoopbackAddress
{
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
