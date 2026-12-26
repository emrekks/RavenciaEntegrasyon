using System.Net;
using System.Net.Sockets;

namespace MarketplaceHub.Infrastructure.Persistence;

// Whether a picture address written as a bare IP is one a marketplace can reach: never loopback, private, link-local or multicast.
internal static class PublicInternetAddress
{
    public static bool Allows(IPAddress address)
    {
        if (IPAddress.IsLoopback(address) || address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any) || address.Equals(IPAddress.None) || address.Equals(IPAddress.IPv6None)) return false;
        if (address.AddressFamily == AddressFamily.InterNetworkV6) return !address.IsIPv6LinkLocal && !address.IsIPv6SiteLocal && !address.IsIPv6Multicast;
        var bytes = address.GetAddressBytes();
        return bytes[0] is not 0 and not 10 and not 127
            && !(bytes[0] == 169 && bytes[1] == 254)
            && !(bytes[0] == 172 && bytes[1] is >= 16 and <= 31)
            && !(bytes[0] == 192 && bytes[1] == 168)
            && bytes[0] < 224;
    }
}
