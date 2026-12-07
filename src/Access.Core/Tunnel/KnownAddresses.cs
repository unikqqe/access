using System.Collections.Concurrent;

namespace Access.Core.Tunnel;

/// <summary>
/// The last IPv4 address each proxy host resolved to (from pings and connects). Used only when a lookup fails,
/// e.g. after moving to another network while connected, so a server change can still find the new server.
/// </summary>
public static class KnownAddresses
{
    static readonly ConcurrentDictionary<string, string> Map = new(StringComparer.OrdinalIgnoreCase);

    public static void Remember(string hostname, string address) => Map[hostname] = address;

    public static string? Get(string hostname) => Map.TryGetValue(hostname, out var a) ? a : null;
}
