using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace Access.Core.Tunnel;

/// <summary>
/// Measures the round-trip time to a proxy host: the time a TCP connect to :443 takes (one SYN /
/// SYN-ACK exchange), best of a few tries. While the tunnel is up the probe socket is pinned to the
/// physical interface; otherwise the tunnel adapter would complete the handshake locally and the
/// reading would be meaningless.
/// </summary>
public static class LatencyProbe
{
    const int Samples = 3;
    const int IP_UNICAST_IF = 31;

    public static async Task<int?> MeasureAsync(string hostname, int port = 443, int timeoutMs = 2000, CancellationToken ct = default)
    {
        IPAddress addr;
        try
        {
            using var dnsCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            dnsCts.CancelAfter(timeoutMs);
            var addrs = await Dns.GetHostAddressesAsync(hostname, AddressFamily.InterNetwork, dnsCts.Token);
            if (addrs.Length == 0) return null;
            addr = addrs[0]; // the same address the tunnel would use
            KnownAddresses.Remember(hostname, addr.ToString());
        }
        catch { return null; }

        var bindIf = BindInterface();
        int? best = null;
        for (int i = 0; i < Samples; i++)
        {
            var ms = await ConnectOnceAsync(addr, port, bindIf, timeoutMs, ct);
            if (ms is int m && (best == null || m < best)) best = m;
            else if (ms == null && best == null && i == 0) return null; // unreachable: don't wait for more timeouts
        }
        return best;
    }

    static readonly object CacheGate = new();
    static (DateTime At, int? Index) _bindCache;

    /// <summary>The physical interface to pin probes to (null when not tunnelled), re-checked every few seconds.</summary>
    static int? BindInterface()
    {
        lock (CacheGate)
        {
            if (DateTime.UtcNow - _bindCache.At < TimeSpan.FromSeconds(5)) return _bindCache.Index;
            int? idx = null;
            try { idx = StaleConnections.PhysicalInterfaceWhileTunnelled(IPAddress.Parse(SingBoxConfig.TunAddressV4)); } catch { }
            _bindCache = (DateTime.UtcNow, idx);
            return idx;
        }
    }

    static async Task<int?> ConnectOnceAsync(IPAddress addr, int port, int? bindIf, int timeoutMs, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeoutMs);
        using var s = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            if (bindIf is int idx)
                s.SetSocketOption(SocketOptionLevel.IP, (SocketOptionName)IP_UNICAST_IF, IPAddress.HostToNetworkOrder(idx));
            var sw = Stopwatch.StartNew();
            await s.ConnectAsync(addr, port, cts.Token);
            sw.Stop();
            return (int)Math.Max(1, Math.Round(sw.Elapsed.TotalMilliseconds));
        }
        catch { return null; }
    }

    /// <summary>Best (lowest) of the data center's tunnel hosts, as urltest would pick.</summary>
    public static async Task<int?> MeasureBestAsync(IEnumerable<string> hostnames, CancellationToken ct = default)
    {
        var results = await Task.WhenAll(hostnames.Select(h => MeasureAsync(h, ct: ct)));
        var ok = results.Where(r => r.HasValue).Select(r => r!.Value).ToList();
        return ok.Count == 0 ? null : ok.Min();
    }
}
