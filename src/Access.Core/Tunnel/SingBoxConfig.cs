using System.Text.Json;
using System.Text.Json.Nodes;
using Access.Core.Windscribe;

namespace Access.Core.Tunnel;

/// <summary>A Windscribe proxy host with its pre-resolved address (resolved by the app before the tunnel starts).</summary>
public sealed record ResolvedHost(string Hostname, string Address);

public enum TunnelMode
{
    /// <summary>Whole-PC capture through a Wintun adapter (needs admin).</summary>
    FullTun,
    /// <summary>Only a local mixed (HTTP+SOCKS) listener — used by the spike and diagnostics.</summary>
    ProbeOnly,
}

public sealed record SingBoxOptions
{
    public required IReadOnlyList<ResolvedHost> Hosts { get; init; }
    public required ProxyCredentials Credentials { get; init; }
    public TunnelMode Mode { get; init; } = TunnelMode.FullTun;
    public int ProbePort { get; init; } = 20808;
    public int ClashApiPort { get; init; }
    public string? ClashApiSecret { get; init; }
    public string? LogPath { get; init; }
    public string AppProcessName { get; init; } = "Access.exe";
    public string TunInterfaceName { get; init; } = "Access";
    public int ProxyPort { get; init; } = 443;
    /// <summary>Domains (and their subdomains) that get real DNS answers instead of fake addresses.</summary>
    public IReadOnlyList<string> RealDnsDomains { get; init; } = Array.Empty<string>();
}

/// <summary>Builds a sing-box 1.14 config (rule-action style; no legacy fields).</summary>
public static class SingBoxConfig
{
    public const string ProxyTag = "proxy";
    public const string DirectTag = "direct";
    /// <summary>The tunnel adapter's IPv4 address; connections through the tunnel use it as their source.</summary>
    public const string TunAddressV4 = "172.19.0.1";
    public const string FakeIpRange = "198.18.0.0/15";

    /// <summary>
    /// Windows' connectivity check compares a DNS answer with a known address, so it needs real answers
    /// or Windows reports "No Internet".
    /// </summary>
    static readonly string[] AlwaysRealDns = { "msftncsi.com", "msftconnecttest.com" };

    /// <summary>"us-central-001.totallyacdn.com" → "totallyacdn.com".</summary>
    public static string ParentDomain(string host)
    {
        var labels = host.Trim('.').Split('.');
        return labels.Length <= 2 ? host.Trim('.') : string.Join('.', labels[^2..]);
    }

    public static string Build(SingBoxOptions o) =>
        BuildNode(o).ToJsonString(new JsonSerializerOptions { WriteIndented = true });

    public static JsonObject BuildNode(SingBoxOptions o)
    {
        if (o.Hosts.Count == 0) throw new ArgumentException("At least one proxy host is required.", nameof(o));

        var outbounds = new JsonArray();
        var memberTags = new List<string>();
        for (int i = 0; i < o.Hosts.Count; i++)
        {
            var h = o.Hosts[i];
            var tag = o.Hosts.Count == 1 ? ProxyTag : $"ws-{i + 1}";
            memberTags.Add(tag);
            outbounds.Add(new JsonObject
            {
                ["type"] = "http",
                ["tag"] = tag,
                ["server"] = h.Address,
                ["server_port"] = o.ProxyPort,
                ["username"] = o.Credentials.Username,
                ["password"] = o.Credentials.Password,
                ["tls"] = new JsonObject
                {
                    ["enabled"] = true,
                    ["server_name"] = h.Hostname,
                },
                ["connect_timeout"] = "8s",
            });
        }
        if (o.Hosts.Count > 1)
        {
            // Failover across the data center's hosts. Nothing here ever falls back to "direct".
            outbounds.Add(new JsonObject
            {
                ["type"] = "urltest",
                ["tag"] = ProxyTag,
                ["outbounds"] = new JsonArray(memberTags.Select(t => (JsonNode)t).ToArray()),
                ["url"] = "https://www.gstatic.com/generate_204",
                ["interval"] = "1m",
                ["tolerance"] = 150,
                ["interrupt_exist_connections"] = true,
            });
        }
        outbounds.Add(new JsonObject { ["type"] = "direct", ["tag"] = DirectTag });

        var inbounds = new JsonArray
        {
            new JsonObject
            {
                ["type"] = "mixed",
                ["tag"] = "probe-in",
                ["listen"] = "127.0.0.1",
                ["listen_port"] = o.ProbePort,
            },
        };

        var root = new JsonObject
        {
            ["log"] = Log(o),
        };

        if (o.Mode == TunnelMode.FullTun)
        {
            inbounds.Insert(0, new JsonObject
            {
                ["type"] = "tun",
                ["tag"] = "tun-in",
                ["interface_name"] = o.TunInterfaceName,
                // IPv6 is captured too, so nothing leaks over v6; DNS only returns A records.
                ["address"] = new JsonArray($"{TunAddressV4}/30", "fdfe:dcba:9876::1/126"),
                ["mtu"] = 9000,
                ["auto_route"] = true,
                ["strict_route"] = true,
                ["stack"] = "mixed",
            });

            // Names are answered at once with a stand-in ("fake") address. When an app connects to it,
            // sing-box swaps the name back in and the Windscribe server resolves it next to the exit, so a
            // new name no longer costs a DNS round trip through the proxy before the connection starts.
            var realDns = AlwaysRealDns
                .Concat(o.RealDnsDomains)
                .Concat(o.Hosts.Select(h => ParentDomain(h.Hostname)))
                .Where(d => d.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(d => (JsonNode)d).ToArray();
            root["dns"] = new JsonObject
            {
                ["servers"] = new JsonArray
                {
                    // DNS-over-HTTPS to 1.1.1.1, carried through the Windscribe proxy (real answers).
                    new JsonObject
                    {
                        ["type"] = "https",
                        ["tag"] = "dns-remote",
                        ["server"] = "1.1.1.1",
                        ["detour"] = ProxyTag,
                    },
                    new JsonObject
                    {
                        ["type"] = "fakeip",
                        ["tag"] = "dns-fake",
                        ["inet4_range"] = FakeIpRange,
                    },
                },
                ["rules"] = new JsonArray
                {
                    // IPv4 only: answer AAAA with "no records" locally instead of asking upstream.
                    new JsonObject { ["query_type"] = new JsonArray("AAAA"), ["action"] = "predefined", ["rcode"] = "NOERROR" },
                    new JsonObject { ["domain_suffix"] = new JsonArray(realDns), ["action"] = "route", ["server"] = "dns-remote" },
                    // Short TTL so stand-in addresses don't linger in app caches after disconnecting.
                    new JsonObject { ["query_type"] = new JsonArray("A"), ["action"] = "route", ["server"] = "dns-fake", ["rewrite_ttl"] = 60 },
                },
                ["final"] = "dns-remote",
                ["strategy"] = "ipv4_only",
            };

            root["route"] = new JsonObject
            {
                ["rules"] = new JsonArray
                {
                    new JsonObject { ["action"] = "sniff" },
                    new JsonObject { ["protocol"] = "dns", ["action"] = "hijack-dns" },
                    new JsonObject { ["port"] = 53, ["action"] = "hijack-dns" },
                    new JsonObject { ["inbound"] = new JsonArray("probe-in"), ["action"] = "route", ["outbound"] = ProxyTag },
                    // The app's own API calls and latency probes go direct (as in the extension's PAC).
                    new JsonObject { ["process_name"] = new JsonArray(o.AppProcessName), ["action"] = "route", ["outbound"] = DirectTag },
                    new JsonObject { ["ip_is_private"] = true, ["action"] = "route", ["outbound"] = DirectTag },
                    // HTTPS proxies carry TCP only: refuse UDP so nothing leaks (QUIC falls back to TCP).
                    new JsonObject { ["network"] = "udp", ["action"] = "reject" },
                },
                ["final"] = ProxyTag,
                ["auto_detect_interface"] = true,
                ["find_process"] = true,
                // Names sing-box must resolve itself (e.g. the app's direct traffic) get real answers.
                ["default_domain_resolver"] = "dns-remote",
            };
        }
        else
        {
            root["route"] = new JsonObject { ["final"] = ProxyTag };
        }

        root["inbounds"] = inbounds;
        root["outbounds"] = outbounds;

        var experimental = new JsonObject();
        if (o.ClashApiPort > 0)
            experimental["clash_api"] = new JsonObject
            {
                ["external_controller"] = $"127.0.0.1:{o.ClashApiPort}",
                ["secret"] = o.ClashApiSecret ?? "",
            };
        if (o.Mode == TunnelMode.FullTun)
            // Keep the name ↔ stand-in address table across engine restarts, so apps that cached an
            // address keep working after the supervisor restarts sing-box.
            experimental["cache_file"] = new JsonObject { ["enabled"] = true, ["store_fakeip"] = true };
        if (experimental.Count > 0) root["experimental"] = experimental;
        return root;
    }

    static JsonObject Log(SingBoxOptions o)
    {
        var log = new JsonObject { ["level"] = "info", ["timestamp"] = true };
        if (!string.IsNullOrEmpty(o.LogPath)) log["output"] = o.LogPath;
        return log;
    }
}
