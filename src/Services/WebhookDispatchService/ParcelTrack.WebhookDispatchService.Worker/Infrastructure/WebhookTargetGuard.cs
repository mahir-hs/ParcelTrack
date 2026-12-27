using System.Net;
using System.Net.Sockets;

namespace ParcelTrack.WebhookDispatchService.Worker.Infrastructure;

/// <summary>
/// Stops tenants from using webhooks to reach internal systems (SSRF).
/// The URL check gives early feedback; the connection check is the real protection, because
/// a public hostname can resolve to a private address at any time.
/// </summary>
public static class WebhookTargetGuard
{
    public const string AllowPrivateNetworksKey = "Webhooks:AllowPrivateNetworks";

    private static readonly IPNetwork[] BlockedNetworks =
    [
        IPNetwork.Parse("0.0.0.0/8"), IPNetwork.Parse("10.0.0.0/8"), IPNetwork.Parse("100.64.0.0/10"),
        IPNetwork.Parse("127.0.0.0/8"), IPNetwork.Parse("169.254.0.0/16"), IPNetwork.Parse("172.16.0.0/12"),
        IPNetwork.Parse("192.0.0.0/24"), IPNetwork.Parse("192.0.2.0/24"), IPNetwork.Parse("192.168.0.0/16"),
        IPNetwork.Parse("198.18.0.0/15"), IPNetwork.Parse("198.51.100.0/24"), IPNetwork.Parse("203.0.113.0/24"),
        IPNetwork.Parse("224.0.0.0/3"),
        IPNetwork.Parse("2001::/32"), IPNetwork.Parse("2001:db8::/32"), IPNetwork.Parse("2002::/16")
    ];

    private static readonly IPNetwork GlobalIPv6 = IPNetwork.Parse("2000::/3");

    public static bool IsPublic(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();

        if (address.AddressFamily == AddressFamily.InterNetworkV6 && !GlobalIPv6.Contains(address))
            return false;

        return !BlockedNetworks.Any(n => n.Contains(address));
    }

    public static bool IsAllowedUrl(string? url, bool allowPrivateNetworks)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            return false;

        if (allowPrivateNetworks)
            return true;

        return !uri.IsLoopback
            && (!IPAddress.TryParse(uri.DnsSafeHost, out var address) || IsPublic(address));
    }

    public static SocketsHttpHandler CreateHandler(bool allowPrivateNetworks)
    {
        // No redirects or proxy: either could take the request somewhere this check does not see
        var handler = new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false };
        if (allowPrivateNetworks)
            return handler;

        handler.ConnectCallback = async (context, cancellationToken) =>
        {
            var addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, cancellationToken);
            if (addresses.Length == 0 || !addresses.All(IsPublic))
                throw new HttpRequestException("Webhook target resolves to a non-public address.");

            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                // Connect to the addresses that were checked, not to the name again
                await socket.ConnectAsync(addresses, context.DnsEndPoint.Port, cancellationToken);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        };
        return handler;
    }
}
