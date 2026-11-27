using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;

namespace Access.Core.Tunnel;

/// <summary>
/// Measures time to complete TCP connect + TLS handshake to a proxy host on :443, directly
/// (the tunnel routes this process direct), which is what a connection through it costs.
/// </summary>
public static class LatencyProbe
{
    public static async Task<int?> MeasureAsync(string hostname, int port = 443, int timeoutMs = 3000, CancellationToken ct = default)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeoutMs);
        try
        {
            var addrs = await Dns.GetHostAddressesAsync(hostname, AddressFamily.InterNetwork, cts.Token);
            if (addrs.Length == 0) return null;
            var sw = Stopwatch.StartNew();
            using var tcp = new TcpClient(AddressFamily.InterNetwork);
            await tcp.ConnectAsync(addrs[0], port, cts.Token);
            using var ssl = new SslStream(tcp.GetStream(), false, (_, _, _, _) => true);
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = hostname }, cts.Token);
            return (int)sw.ElapsedMilliseconds;
        }
        catch { return null; }
    }

    /// <summary>Best (lowest) of the first few hosts of a data center.</summary>
    public static async Task<int?> MeasureBestAsync(IEnumerable<string> hostnames, CancellationToken ct = default)
    {
        var results = await Task.WhenAll(hostnames.Take(2).Select(h => MeasureAsync(h, ct: ct)));
        var ok = results.Where(r => r.HasValue).Select(r => r!.Value).ToList();
        return ok.Count == 0 ? null : ok.Min();
    }
}
