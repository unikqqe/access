using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace Access.Core.Tunnel;

/// <summary>An IPv4 TCP connection as Windows reports it.</summary>
public readonly record struct TcpConnection(int State, IPAddress Local, int LocalPort, IPAddress Remote, int RemotePort, int Pid)
{
    public const int Established = 5;
}

/// <summary>
/// Windows keeps an already-open TCP connection on the interface that owns its source address, so
/// connections opened before the tunnel came up keep going out over Wi-Fi/Ethernet even after the
/// tunnel's routes are in place. Resetting them makes the apps reconnect, and the new connections
/// follow the tunnel's routes.
/// </summary>
public static class StaleConnections
{
    /// <summary>True for an established connection that bypasses the tunnel and should be reset.</summary>
    public static bool ShouldReset(TcpConnection c, IPAddress tunAddress, IReadOnlySet<int> keepPids) =>
        c.State == TcpConnection.Established
        && !keepPids.Contains(c.Pid)
        && !c.Local.Equals(tunAddress)           // already inside the tunnel
        && !IPAddress.IsLoopback(c.Local)
        && !IsLocalNetwork(c.Remote);             // LAN traffic is routed direct by design

    /// <summary>Loopback, RFC 1918, link-local, CGNAT and unspecified addresses.</summary>
    public static bool IsLocalNetwork(IPAddress a)
    {
        if (IPAddress.IsLoopback(a)) return true;
        var b = a.GetAddressBytes();
        if (b.Length != 4) return false;
        return b[0] == 0 || b[0] == 10
            || b[0] == 172 && b[1] is >= 16 and <= 31
            || b[0] == 192 && b[1] == 168
            || b[0] == 169 && b[1] == 254
            || b[0] == 100 && b[1] is >= 64 and <= 127;
    }

    /// <summary>
    /// Waits until Windows routes Internet traffic into the tunnel adapter (sing-box's API can answer
    /// before its routes are installed). Returns false on timeout.
    /// </summary>
    public static async Task<bool> WaitForTunnelRouteAsync(IPAddress tunAddress, TimeSpan timeout, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (true)
        {
            if (TunnelIsDefaultRoute(tunAddress)) return true;
            if (DateTime.UtcNow >= deadline) return false;
            await Task.Delay(100, ct);
        }
    }

    public static bool TunnelIsDefaultRoute(IPAddress tunAddress)
    {
        var tunIndex = InterfaceIndexOf(tunAddress);
        return tunIndex != null && BestInterfaceFor(IPAddress.Parse("1.1.1.1")) == tunIndex;
    }

    /// <summary>Resets every IPv4 connection that <see cref="ShouldReset"/> selects. Needs admin.</summary>
    public static (int Reset, int Failed) ResetOutsideTunnel(IPAddress tunAddress, IReadOnlySet<int> keepPids)
    {
        int reset = 0, failed = 0;
        foreach (var (row, conn) in ReadTcpTable())
        {
            if (!ShouldReset(conn, tunAddress, keepPids)) continue;
            var r = new MIB_TCPROW
            {
                dwState = MIB_TCP_STATE_DELETE_TCB,
                dwLocalAddr = row.dwLocalAddr, dwLocalPort = row.dwLocalPort,
                dwRemoteAddr = row.dwRemoteAddr, dwRemotePort = row.dwRemotePort,
            };
            if (SetTcpEntry(ref r) == 0) reset++; else failed++;
        }
        return (reset, failed);
    }

    /// <summary>Clears the Windows DNS cache (so no tunnel-only answers outlive the tunnel).</summary>
    public static void FlushDnsCache()
    {
        try { DnsFlushResolverCache(); } catch { /* best effort */ }
    }

    /// <summary>
    /// Index of the physical interface that carries Internet traffic, but only while the tunnel owns the
    /// default route; null when traffic isn't being captured (no binding needed then).
    /// </summary>
    public static int? PhysicalInterfaceWhileTunnelled(IPAddress tunAddress)
    {
        var tunIndex = InterfaceIndexOf(tunAddress);
        if (tunIndex == null || BestInterfaceFor(IPAddress.Parse("1.1.1.1")) != tunIndex) return null;
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up
                || ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
            var props = ni.GetIPProperties();
            if (props.UnicastAddresses.Any(u => u.Address.Equals(tunAddress))) continue;
            if (!props.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any))) continue;
            try { return props.GetIPv4Properties().Index; } catch (NetworkInformationException) { }
        }
        return null;
    }

    static int? InterfaceIndexOf(IPAddress address)
    {
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            var props = ni.GetIPProperties();
            if (!props.UnicastAddresses.Any(u => u.Address.Equals(address))) continue;
            try { return props.GetIPv4Properties().Index; } catch (NetworkInformationException) { return null; }
        }
        return null;
    }

    static int? BestInterfaceFor(IPAddress destination)
    {
        var dest = BitConverter.ToUInt32(destination.GetAddressBytes(), 0);
        return GetBestInterface(dest, out var index) == 0 ? (int)index : null;
    }

    static List<(MIB_TCPROW_OWNER_PID Row, TcpConnection Conn)> ReadTcpTable()
    {
        var result = new List<(MIB_TCPROW_OWNER_PID, TcpConnection)>();
        int size = 0;
        GetExtendedTcpTable(IntPtr.Zero, ref size, false, AF_INET, TCP_TABLE_OWNER_PID_ALL, 0);
        for (int attempt = 0; attempt < 3; attempt++)
        {
            size += 4096; // the table can grow between the two calls
            var buf = Marshal.AllocHGlobal(size);
            try
            {
                var err = GetExtendedTcpTable(buf, ref size, false, AF_INET, TCP_TABLE_OWNER_PID_ALL, 0);
                if (err == ERROR_INSUFFICIENT_BUFFER) continue;
                if (err != 0) return result;
                var count = Marshal.ReadInt32(buf);
                var rowSize = Marshal.SizeOf<MIB_TCPROW_OWNER_PID>();
                for (int i = 0; i < count; i++)
                {
                    var row = Marshal.PtrToStructure<MIB_TCPROW_OWNER_PID>(buf + 4 + i * rowSize);
                    result.Add((row, new TcpConnection(
                        (int)row.dwState,
                        new IPAddress(row.dwLocalAddr), Port(row.dwLocalPort),
                        new IPAddress(row.dwRemoteAddr), Port(row.dwRemotePort),
                        (int)row.dwOwningPid)));
                }
                return result;
            }
            finally { Marshal.FreeHGlobal(buf); }
        }
        return result;
    }

    static int Port(uint networkOrder) => (int)(((networkOrder & 0xFF) << 8) | ((networkOrder >> 8) & 0xFF));

    // ---------------- Win32 ----------------

    const int AF_INET = 2;
    const int TCP_TABLE_OWNER_PID_ALL = 5;
    const uint ERROR_INSUFFICIENT_BUFFER = 122;
    const uint MIB_TCP_STATE_DELETE_TCB = 12;

    [StructLayout(LayoutKind.Sequential)]
    struct MIB_TCPROW_OWNER_PID
    {
        public uint dwState, dwLocalAddr, dwLocalPort, dwRemoteAddr, dwRemotePort, dwOwningPid;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct MIB_TCPROW
    {
        public uint dwState, dwLocalAddr, dwLocalPort, dwRemoteAddr, dwRemotePort;
    }

    [DllImport("iphlpapi.dll")]
    static extern uint GetExtendedTcpTable(IntPtr pTcpTable, ref int pdwSize, bool bOrder, int ulAf, int tableClass, uint reserved);

    [DllImport("iphlpapi.dll")]
    static extern uint SetTcpEntry(ref MIB_TCPROW pTcpRow);

    [DllImport("iphlpapi.dll")]
    static extern uint GetBestInterface(uint dwDestAddr, out uint pdwBestIfIndex);

    [DllImport("dnsapi.dll")]
    static extern bool DnsFlushResolverCache();
}
