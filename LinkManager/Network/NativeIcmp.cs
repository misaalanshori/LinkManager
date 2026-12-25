using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace LinkManager.Network;

/// <summary>
/// Direct Win32 ICMP echo wrapper using iphlpapi.dll's IcmpSendEcho2Ex.
/// Unlike ping.exe (which returns exit code 0 even for "Destination net unreachable"),
/// this checks the actual IP_STATUS field (IP_SUCCESS == 0) and avoids spawning processes.
/// </summary>
internal static class NativeIcmp
{
    private const uint IpSuccess = 0;

    [DllImport("iphlpapi.dll", SetLastError = true, ExactSpelling = true)]
    private static extern IntPtr IcmpCreateFile();

    [DllImport("iphlpapi.dll", SetLastError = true, ExactSpelling = true)]
    private static extern bool IcmpCloseHandle(IntPtr handle);

    [DllImport("iphlpapi.dll", SetLastError = true, ExactSpelling = true)]
    private static extern uint IcmpSendEcho2Ex(
        IntPtr icmpHandle,
        IntPtr hEvent,
        IntPtr apcRoutine,
        IntPtr apcContext,
        uint sourceAddress,
        uint destinationAddress,
        byte[] requestData,
        ushort requestSize,
        IntPtr requestOptions,
        byte[] replyBuffer,
        uint replySize,
        uint timeout);

    /// <summary>
    /// Sends a single IPv4 ICMP echo request from <paramref name="sourceIp"/> to
    /// <paramref name="destIp"/> and returns true only on IP_SUCCESS (status == 0).
    /// </summary>
    internal static bool SendEcho(IPAddress sourceIp, IPAddress destIp, int timeoutMs)
    {
        if (sourceIp.AddressFamily != AddressFamily.InterNetwork ||
            destIp.AddressFamily != AddressFamily.InterNetwork)
            return false;

        var handle = IcmpCreateFile();
        if (handle == IntPtr.Zero || handle == new IntPtr(-1))
            return false;

        try
        {
            uint src = BitConverter.ToUInt32(sourceIp.GetAddressBytes(), 0);
            uint dst = BitConverter.ToUInt32(destIp.GetAddressBytes(), 0);
            var req = new byte[32];
            var reply = new byte[256]; // safely oversized for both x86 and x64 reply layouts

            uint count = IcmpSendEcho2Ex(
                handle,
                IntPtr.Zero,
                IntPtr.Zero,
                IntPtr.Zero,
                src,
                dst,
                req,
                (ushort)req.Length,
                IntPtr.Zero,
                reply,
                (uint)reply.Length,
                (uint)Math.Max(100, timeoutMs));

            // Byte offset 4 is Status (uint32) in both ICMP_ECHO_REPLY and ICMP_ECHO_REPLY32.
            return count > 0 && BitConverter.ToUInt32(reply, 4) == IpSuccess;
        }
        catch
        {
            return false;
        }
        finally
        {
            IcmpCloseHandle(handle);
        }
    }
}
