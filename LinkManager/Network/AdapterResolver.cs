using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace LinkManager.Network;

/// <summary>
/// Resolves adapter identifiers (IP, Name, or Description) to live
/// NetworkInterface objects. Called every poll tick — never caches results.
/// </summary>
public static class AdapterResolver
{
    /// <summary>
    /// Returns the current IPv4 address of the adapter matching <paramref name="identifier"/>,
    /// or null if the adapter is absent, unplugged, or still negotiating DHCP.
    /// </summary>
    public static string? ResolveIp(string identifier)
        => ResolveIp(identifier, ResolveInterface(identifier));

    /// <summary>
    /// Returns the current IPv4 address from an already-resolved interface,
    /// or null if the interface is null or has no IPv4 address.
    /// </summary>
    public static string? ResolveIp(string identifier, NetworkInterface? iface)
    {
        if (iface == null) return null;

        // If identifier is a direct IP, return it as-is (already validated in ResolveInterface)
        if (IPAddress.TryParse(identifier, out var parsedIp))
        {
            return parsedIp.ToString();
        }

        // Otherwise return the first IPv4 assigned to this interface
        return GetFirstIpv4(iface);
    }

    /// <summary>
    /// Returns the live <see cref="NetworkInterface"/> matching <paramref name="identifier"/>,
    /// or null if not found or not Up.
    /// </summary>
    public static NetworkInterface? ResolveInterface(string identifier)
    {
        if (string.IsNullOrWhiteSpace(identifier)) return null;

        bool isDirectIp = IPAddress.TryParse(identifier, out var parsedIp);
        NetworkInterface? fallback = null;

        foreach (var iface in NetworkInterface.GetAllNetworkInterfaces())
        {
            // Skip adapters that are not operational
            if (iface.OperationalStatus != OperationalStatus.Up) continue;

            var props = iface.GetIPProperties();

            if (isDirectIp)
            {
                // Match by IP: check if this adapter currently holds the given IP
                foreach (var unicast in props.UnicastAddresses)
                {
                    if (unicast.Address.Equals(parsedIp))
                        return iface;
                }
            }
            else
            {
                // Match by Name (exact) or Description (contains, case-insensitive)
                bool nameMatch = iface.Name.Equals(identifier, StringComparison.OrdinalIgnoreCase);
                bool descMatch = iface.Description.Contains(identifier, StringComparison.OrdinalIgnoreCase);

                if (nameMatch || descMatch)
                {
                    // Prefer an interface that already has a usable (non-APIPA) IPv4 address
                    if (GetFirstIpv4(iface) != null)
                        return iface;

                    fallback ??= iface;
                }
            }
        }

        return fallback;
    }

    /// <summary>
    /// Returns the IPv4 interface index used by netsh commands, or -1 if not found.
    /// </summary>
    public static int ResolveInterfaceIndex(string identifier)
        => GetIpv4InterfaceIndex(ResolveInterface(identifier));

    /// <summary>
    /// Returns the IPv4 interface index for an already-resolved interface, or -1 if unavailable.
    /// </summary>
    public static int GetIpv4InterfaceIndex(NetworkInterface? iface)
    {
        if (iface == null) return -1;

        try
        {
            return iface.GetIPProperties().GetIPv4Properties()?.Index ?? -1;
        }
        catch
        {
            return -1;
        }
    }

    /// <summary>
    /// Returns valid IPv4 DNS servers configured on an already-resolved interface,
    /// excluding loopback, Any (0.0.0.0), and None (255.255.255.255).
    /// </summary>
    public static IReadOnlyList<IPAddress> GetIpv4DnsServers(NetworkInterface? iface)
    {
        if (iface == null) return Array.Empty<IPAddress>();

        try
        {
            var servers = new List<IPAddress>();
            foreach (var addr in iface.GetIPProperties().DnsAddresses)
            {
                if (addr.AddressFamily != AddressFamily.InterNetwork) continue;
                if (IPAddress.IsLoopback(addr) || addr.Equals(IPAddress.Any) || addr.Equals(IPAddress.None))
                    continue;
                servers.Add(addr);
            }
            return servers;
        }
        catch
        {
            return Array.Empty<IPAddress>();
        }
    }

    /// <summary>
    /// Returns the first usable IPv4 default gateway configured on an already-resolved interface,
    /// excluding loopback, Any (0.0.0.0), and None (255.255.255.255).
    /// </summary>
    public static string? GetFirstIpv4Gateway(NetworkInterface? iface)
    {
        if (iface == null) return null;

        try
        {
            foreach (var gw in iface.GetIPProperties().GatewayAddresses)
            {
                var addr = gw.Address;
                if (addr.AddressFamily != AddressFamily.InterNetwork) continue;
                if (IPAddress.IsLoopback(addr) || addr.Equals(IPAddress.Any) || addr.Equals(IPAddress.None))
                    continue;
                return addr.ToString();
            }
            return null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Returns the first usable IPv4 unicast address (excluding loopback, Any, None,
    /// and APIPA 169.254.0.0/16) from an interface, or null.
    /// </summary>
    private static string? GetFirstIpv4(NetworkInterface iface)
    {
        foreach (var unicast in iface.GetIPProperties().UnicastAddresses)
        {
            if (IsUsableIpv4(unicast.Address))
                return unicast.Address.ToString();
        }
        return null;
    }

    private static bool IsUsableIpv4(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork)
            return false;

        if (IPAddress.IsLoopback(address) || address.Equals(IPAddress.Any) || address.Equals(IPAddress.None))
            return false;

        // Exclude APIPA / link-local addresses (169.254.0.0/16) assigned before DHCP completes
        var bytes = address.GetAddressBytes();
        if (bytes[0] == 169 && bytes[1] == 254)
            return false;

        return true;
    }
}
