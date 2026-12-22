using System.Net;
using System.Net.Sockets;

namespace B1Agent.Core.Connections;

/// <summary>
/// Stops a public deployment from being used to reach private networks (SSRF). Every outgoing connection to a
/// user-supplied Service Layer goes through <see cref="ConnectAsync"/>, which resolves the host and refuses
/// loopback, private, link-local and similar ranges. Checking at connect time (not only when the URL is entered)
/// also defeats DNS rebinding.
/// </summary>
public static class NetworkGuard
{
    private static readonly IPNetwork[] NonPublicV4 = Networks(
        "0.0.0.0/8", "10.0.0.0/8", "127.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16",
        "100.64.0.0/10",                                                     // carrier-grade NAT, Tailscale
        "169.254.0.0/16",                                                    // link-local, cloud metadata
        "192.0.0.0/24", "198.18.0.0/15",                                     // protocol assignments, benchmarking
        "192.0.2.0/24", "198.51.100.0/24", "203.0.113.0/24",                 // documentation
        "224.0.0.0/3");                                                      // multicast, reserved, broadcast

    // IPv6 has a single public range. Everything outside it is refused: loopback, unique local, link-local, NAT64...
    private static readonly IPNetwork PublicV6 = IPNetwork.Parse("2000::/3");

    private static readonly IPNetwork[] NonPublicV6 = Networks(
        "2002::/16", "2001::/32",                                            // 6to4 and Teredo embed an IPv4 address
        "2001:db8::/32");                                                    // documentation

    public static bool IsPublic(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        return address.AddressFamily == AddressFamily.InterNetworkV6
            ? PublicV6.Contains(address) && !NonPublicV6.Any(n => n.Contains(address))
            : !NonPublicV4.Any(n => n.Contains(address));
    }

    private static IPNetwork[] Networks(params string[] cidrs) => cidrs.Select(IPNetwork.Parse).ToArray();

    /// <summary>A SocketsHttpHandler.ConnectCallback that only opens sockets to allowed addresses.</summary>
    public static async ValueTask<Stream> ConnectAsync(DnsEndPoint endpoint, bool allowPrivate, CancellationToken ct)
    {
        var addresses = IPAddress.TryParse(endpoint.Host, out var literal)
            ? [literal]
            : await Dns.GetHostAddressesAsync(endpoint.Host, ct);

        var allowed = addresses.Where(a => allowPrivate || IsPublic(a)).ToArray();
        if (allowed.Length == 0)
            throw new HttpRequestException($"'{endpoint.Host}' resolves to a private or reserved address, which this server does not connect to.");

        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(allowed, endpoint.Port, ct);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}
