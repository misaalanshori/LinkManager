using System.Net;
using System.Net.Sockets;
using System.Text;

namespace LinkManager.Network;

/// <summary>
/// Resolves IPv4 A records over UDP directly through a specific network adapter
/// (bypassing the OS default-route DNS resolver/cache) and pins sockets to that
/// adapter using Winsock IP_UNICAST_IF + Bind.
/// </summary>
internal static class AdapterDnsResolver
{
    private const int IpUnicastIfOption = 31; // Winsock IP_UNICAST_IF
    private const int DnsPort = 53;

    private static readonly IPAddress CloudflareDns = IPAddress.Parse("1.1.1.1");
    private static readonly IPAddress GoogleDns = IPAddress.Parse("8.8.8.8");
    private static readonly IPAddress Quad9Dns = IPAddress.Parse("9.9.9.9");

    /// <summary>
    /// Pins a socket to the specified IPv4 interface index (via Winsock IP_UNICAST_IF
    /// in network byte order) and binds it to the adapter's source IP.
    /// </summary>
    internal static void BindSocketToAdapter(Socket socket, IPAddress sourceIp, int interfaceIndex)
    {
        if (interfaceIndex > 0)
        {
            try
            {
                int netOrderIndex = IPAddress.HostToNetworkOrder(interfaceIndex);
                socket.SetSocketOption(SocketOptionLevel.IP, (SocketOptionName)IpUnicastIfOption, netOrderIndex);
            }
            catch (SocketException)
            {
                // Fallback to source-IP bind only on exotic virtual interfaces that reject IP_UNICAST_IF.
            }
        }

        socket.Bind(new IPEndPoint(sourceIp, 0));
    }

    /// <summary>
    /// Resolves <paramref name="host"/> to an IPv4 address using UDP DNS queries routed
    /// through <paramref name="sourceIp"/> / <paramref name="interfaceIndex"/>.
    /// Returns null if all DNS server attempts fail.
    /// </summary>
    internal static async Task<IPAddress?> ResolveIpv4Async(
        string host,
        IPAddress sourceIp,
        int interfaceIndex,
        IReadOnlyList<IPAddress>? adapterDnsServers,
        int timeoutMs,
        CancellationToken ct)
    {
        // Literal IP fast path (return IPv4 directly; reject IPv6 literals instead of sending malformed A queries)
        if (IPAddress.TryParse(host, out var literal))
            return literal.AddressFamily == AddressFamily.InterNetwork ? literal : null;

        var candidates = BuildServerCandidates(adapterDnsServers);
        int perServerTimeoutMs = Math.Clamp(timeoutMs / 2, 300, 800);

        ushort txId = (ushort)Random.Shared.Next(1, 65536);
        var query = BuildAQuery(host, txId);
        if (query == null)
            return null;

        var recvBuf = new byte[512];

        foreach (var server in candidates)
        {
            ct.ThrowIfCancellationRequested();

            try
            {
                using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                BindSocketToAdapter(socket, sourceIp, interfaceIndex);
                socket.Connect(server, DnsPort);

                using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                attemptCts.CancelAfter(perServerTimeoutMs);

                await socket.SendAsync(query, attemptCts.Token);
                int received = await socket.ReceiveAsync(recvBuf, attemptCts.Token);

                var resolved = ParseAResponse(recvBuf, received, txId);
                if (resolved != null)
                    return resolved;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // Per-server timeout — try the next DNS server.
            }
            catch (SocketException)
            {
                // Unreachable or refused — try the next DNS server.
            }
        }

        return null;
    }

    private static List<IPAddress> BuildServerCandidates(IReadOnlyList<IPAddress>? adapterDnsServers)
    {
        var list = new List<IPAddress>();

        void AddIfValid(IPAddress addr)
        {
            if (addr.AddressFamily != AddressFamily.InterNetwork) return;
            if (IPAddress.IsLoopback(addr) || addr.Equals(IPAddress.Any) || addr.Equals(IPAddress.None))
                return;
            if (!list.Contains(addr))
                list.Add(addr);
        }

        // 1. First valid adapter DNS server (if any)
        if (adapterDnsServers != null && adapterDnsServers.Count > 0)
            AddIfValid(adapterDnsServers[0]);

        // 2. 1.1.1.1
        AddIfValid(CloudflareDns);

        // 3. Remaining valid adapter DNS servers
        if (adapterDnsServers != null)
        {
            for (int i = 1; i < adapterDnsServers.Count; i++)
                AddIfValid(adapterDnsServers[i]);
        }

        // 4. 8.8.8.8, 9.9.9.9
        AddIfValid(GoogleDns);
        AddIfValid(Quad9Dns);

        return list;
    }

    private static byte[]? BuildAQuery(string host, ushort txId)
    {
        var trimmed = host.TrimEnd('.');
        if (string.IsNullOrEmpty(trimmed)) return null;

        var labels = trimmed.Split('.');
        using var ms = new MemoryStream(64);

        // Header (12 bytes)
        ms.WriteByte((byte)(txId >> 8));
        ms.WriteByte((byte)(txId & 0xFF));
        ms.WriteByte(0x01); // RD = 1 (recursion desired)
        ms.WriteByte(0x00);
        ms.WriteByte(0x00); // QDCOUNT = 1
        ms.WriteByte(0x01);
        ms.WriteByte(0x00); // ANCOUNT = 0
        ms.WriteByte(0x00);
        ms.WriteByte(0x00); // NSCOUNT = 0
        ms.WriteByte(0x00);
        ms.WriteByte(0x00); // ARCOUNT = 0
        ms.WriteByte(0x00);

        // QNAME
        foreach (var label in labels)
        {
            var bytes = Encoding.ASCII.GetBytes(label);
            if (bytes.Length == 0 || bytes.Length > 63)
                return null;
            ms.WriteByte((byte)bytes.Length);
            ms.Write(bytes, 0, bytes.Length);
        }
        ms.WriteByte(0x00); // root terminator

        // QTYPE = A (1), QCLASS = IN (1)
        ms.WriteByte(0x00);
        ms.WriteByte(0x01);
        ms.WriteByte(0x00);
        ms.WriteByte(0x01);

        return ms.ToArray();
    }

    private static IPAddress? ParseAResponse(byte[] resp, int length, ushort expectedTxId)
    {
        if (length < 12) return null;

        ushort txId = ReadUInt16(resp, 0);
        if (txId != expectedTxId) return null;

        bool isResponse = (resp[2] & 0x80) != 0;
        int rcode = resp[3] & 0x0F;
        if (!isResponse || rcode != 0) return null;

        int qdCount = ReadUInt16(resp, 4);
        int anCount = ReadUInt16(resp, 6);

        int offset = 12;

        // Skip questions
        for (int i = 0; i < qdCount; i++)
        {
            offset = SkipName(resp, length, offset);
            if (offset < 0 || offset + 4 > length) return null;
            offset += 4; // QTYPE + QCLASS
        }

        // Scan answers for first valid IPv4 A record (skipping CNAMEs and others)
        for (int i = 0; i < anCount; i++)
        {
            offset = SkipName(resp, length, offset);
            if (offset < 0 || offset + 10 > length) return null;

            ushort type = ReadUInt16(resp, offset);
            ushort cls = ReadUInt16(resp, offset + 2);
            // TTL is 4 bytes at offset + 4
            ushort rdLen = ReadUInt16(resp, offset + 8);
            offset += 10;

            if (offset + rdLen > length) return null;

            if (type == 1 && cls == 1 && rdLen == 4)
            {
                var ip = new IPAddress(resp.AsSpan(offset, 4));
                if (!ip.Equals(IPAddress.Any))
                    return ip;
            }

            offset += rdLen;
        }

        return null;
    }

    private static int SkipName(byte[] resp, int length, int offset)
    {
        while (offset < length)
        {
            byte len = resp[offset];
            if (len == 0)
                return offset + 1;

            if ((len & 0xC0) == 0xC0)
            {
                // Compression pointer (2 bytes)
                if (offset + 1 >= length) return -1;
                return offset + 2;
            }

            if ((len & 0xC0) != 0)
                return -1; // reserved label type

            offset += 1 + len;
        }

        return -1;
    }

    private static ushort ReadUInt16(byte[] buf, int offset)
        => (ushort)((buf[offset] << 8) | buf[offset + 1]);
}
