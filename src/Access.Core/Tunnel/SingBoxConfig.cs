using System.Text.Json;
using System.Text.Json.Nodes;
using Access.Core.Windscribe;

namespace Access.Core.Tunnel;

/// <summary>A Windscribe proxy host with its pre-resolved address (resolved by the app before the tunnel starts).</summary>
public sealed record ResolvedHost(string Hostname, string Address);

/// <summary>
/// The tunnel runs as two sing-box processes, so the server can change without the tunnel going down:
/// <list type="bullet">
/// <item>The <b>front</b> engine (<see cref="SingBoxConfig.BuildFront"/>) owns the Wintun adapter, DNS and the
/// routing rules for the whole connection. Its only way out is a selector over two local "slots".</item>
/// <item>An <b>upstream</b> engine (<see cref="SingBoxConfig.Build"/>) serves one slot and carries traffic to one
/// Windscribe data center. Switching servers starts a new upstream on the free slot, checks it, moves the
/// selector over and stops the old one. The adapter and its routes never go away, so nothing leaks.</item>
/// </list>
/// </summary>
public sealed record SingBoxOptions
{
    public required IReadOnlyList<ResolvedHost> Hosts { get; init; }
    public required ProxyCredentials Credentials { get; init; }
    /// <summary>Local mixed (HTTP+SOCKS) listener on 127.0.0.1 that carries traffic to Windscribe.</summary>
    public int ListenPort { get; init; } = 20808;
    /// <summary>When set, the listener requires these credentials (the front engine knows them).</summary>
    public string? ListenUsername { get; init; }
    public string? ListenPassword { get; init; }
    public int ClashApiPort { get; init; }
    public string? ClashApiSecret { get; init; }
    public string? LogPath { get; init; }
    public int ProxyPort { get; init; } = 443;
}

/// <summary>The long-lived engine that owns the tunnel adapter (see <see cref="SingBoxOptions"/>).</summary>
public sealed record FrontOptions
{
    /// <summary>The two local ports upstream engines listen on.</summary>
    public required IReadOnlyList<int> SlotPorts { get; init; }
    public required string SlotUsername { get; init; }
    public required string SlotPassword { get; init; }
    /// <summary>Index into <see cref="SlotPorts"/> that traffic uses at start.</summary>
    public int ActiveSlot { get; init; }
    /// <summary>The engine's own path: upstream engines are this exe too, and their traffic to Windscribe goes direct.</summary>
    public required string EnginePath { get; init; }
    public int ProbePort { get; init; } = 20808;
    public int ClashApiPort { get; init; }
    public string? ClashApiSecret { get; init; }
    public string? LogPath { get; init; }
    public string AppProcessName { get; init; } = "Access.exe";
    public string TunInterfaceName { get; init; } = "Access";
    /// <summary>Domains (and their subdomains) that get real DNS answers through the proxy instead of fake addresses.</summary>
    public IReadOnlyList<string> RealDnsDomains { get; init; } = Array.Empty<string>();
    /// <summary>
    /// The Windscribe proxy servers' own names (exact names, not their domains). They get real answers from
    /// <see cref="DirectDnsServer"/>, so a new server can be looked up even when the current one has stopped answering.
    /// </summary>
    public IReadOnlyList<string> ProxyHosts { get; init; } = Array.Empty<string>();
    /// <summary>The network's own DNS server (IPv4), read before the tunnel starts. Null: use the proxy for those too.</summary>
    public string? DirectDnsServer { get; init; }
}

/// <summary>Builds sing-box 1.14 configs (rule-action style; no legacy fields).</summary>
public static class SingBoxConfig
{
    public const string ProxyTag = "proxy";
    public const string DirectTag = "direct";
    /// <summary>The tunnel adapter's IPv4 address; connections through the tunnel use it as their source.</summary>
    public const string TunAddressV4 = "172.19.0.1";
    public const string FakeIpRange = "198.18.0.0/15";
    public static readonly string[] SlotTags = { "slot-a", "slot-b" };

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

    /// <summary>An exact, case-insensitive match for a Windows path in sing-box's (Go RE2) regex syntax.</summary>
    public static string ExactPathRegex(string path)
    {
        var sb = new System.Text.StringBuilder("(?i)^");
        foreach (var c in path)
        {
            if (@"\.+*?()|[]{}^$".Contains(c)) sb.Append('\\');
            sb.Append(c);
        }
        return sb.Append('$').ToString();
    }

    static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    public static string Build(SingBoxOptions o) => BuildNode(o).ToJsonString(Indented);
    public static string BuildFront(FrontOptions o) => BuildFrontNode(o).ToJsonString(Indented);

    /// <summary>An upstream engine: a local listener whose traffic goes to one data center's Windscribe hosts.</summary>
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

        var listener = new JsonObject
        {
            ["type"] = "mixed",
            ["tag"] = "listen-in",
            ["listen"] = "127.0.0.1",
            ["listen_port"] = o.ListenPort,
        };
        if (!string.IsNullOrEmpty(o.ListenUsername) && !string.IsNullOrEmpty(o.ListenPassword))
            listener["users"] = new JsonArray(new JsonObject { ["username"] = o.ListenUsername, ["password"] = o.ListenPassword });

        var root = new JsonObject
        {
            ["log"] = Log(o.LogPath),
            ["inbounds"] = new JsonArray(listener),
            ["outbounds"] = outbounds,
            ["route"] = new JsonObject { ["final"] = ProxyTag },
        };
        if (ClashApi(o.ClashApiPort, o.ClashApiSecret) is { } api)
            root["experimental"] = new JsonObject { ["clash_api"] = api };
        return root;
    }

    /// <summary>The front engine: whole-PC capture through a Wintun adapter (needs admin), out through a slot only.</summary>
    public static JsonObject BuildFrontNode(FrontOptions o)
    {
        if (o.SlotPorts.Count != SlotTags.Length) throw new ArgumentException("Exactly two slot ports are required.", nameof(o));
        if (o.ActiveSlot < 0 || o.ActiveSlot >= SlotTags.Length) throw new ArgumentOutOfRangeException(nameof(o), "ActiveSlot must be 0 or 1.");

        var outbounds = new JsonArray();
        for (var i = 0; i < SlotTags.Length; i++)
            outbounds.Add(new JsonObject
            {
                ["type"] = "socks",
                ["tag"] = SlotTags[i],
                ["server"] = "127.0.0.1",
                ["server_port"] = o.SlotPorts[i],
                ["version"] = "5",
                ["username"] = o.SlotUsername,
                ["password"] = o.SlotPassword,
            });
        // The only way out for tunnelled traffic. It holds the two slots and nothing else: if the upstream
        // engine behind the selected slot is gone, connections fail instead of going direct.
        outbounds.Add(new JsonObject
        {
            ["type"] = "selector",
            ["tag"] = ProxyTag,
            ["outbounds"] = new JsonArray(SlotTags.Select(t => (JsonNode)t).ToArray()),
            ["default"] = SlotTags[o.ActiveSlot],
            // After a switch, connections still on the old server are closed so their apps reconnect.
            ["interrupt_exist_connections"] = true,
        });
        outbounds.Add(new JsonObject { ["type"] = "direct", ["tag"] = DirectTag });

        var inbounds = new JsonArray
        {
            new JsonObject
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
            },
            new JsonObject
            {
                ["type"] = "mixed",
                ["tag"] = "probe-in",
                ["listen"] = "127.0.0.1",
                ["listen_port"] = o.ProbePort,
            },
        };

        // Names are answered at once with a stand-in ("fake") address. When an app connects to it,
        // sing-box swaps the name back in and the Windscribe server resolves it next to the exit, so a
        // new name no longer costs a DNS round trip through the proxy before the connection starts.
        static JsonNode[] Suffixes(IEnumerable<string> domains) => domains
            .Where(d => d.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(d => (JsonNode)d).ToArray();

        var dnsServers = new JsonArray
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
        };
        var proxyDnsServer = "dns-remote";
        if (!string.IsNullOrEmpty(o.DirectDnsServer))
        {
            // The network's own resolver, reached directly. Only the proxy servers' exact names are sent here:
            // the same lookups the app makes before connecting, and the only way to find a new server
            // when the current one has stopped answering. Everything else under those domains (the API, for
            // one) still resolves through the proxy.
            dnsServers.Add(new JsonObject
            {
                ["type"] = "udp",
                ["tag"] = "dns-direct",
                ["server"] = o.DirectDnsServer,
            });
            proxyDnsServer = "dns-direct";
        }
        var dnsRules = new JsonArray
        {
            // IPv4 only: answer AAAA with "no records" locally instead of asking upstream.
            new JsonObject { ["query_type"] = new JsonArray("AAAA"), ["action"] = "predefined", ["rcode"] = "NOERROR" },
        };
        if (Suffixes(o.ProxyHosts) is { Length: > 0 } proxyHosts)
            dnsRules.Add(new JsonObject { ["domain"] = new JsonArray(proxyHosts), ["action"] = "route", ["server"] = proxyDnsServer });
        dnsRules.Add(new JsonObject { ["domain_suffix"] = new JsonArray(Suffixes(AlwaysRealDns.Concat(o.RealDnsDomains))), ["action"] = "route", ["server"] = "dns-remote" });
        // Short TTL so stand-in addresses don't linger in app caches after disconnecting.
        dnsRules.Add(new JsonObject { ["query_type"] = new JsonArray("A"), ["action"] = "route", ["server"] = "dns-fake", ["rewrite_ttl"] = 60 });

        var root = new JsonObject
        {
            ["log"] = Log(o.LogPath),
            ["dns"] = new JsonObject
            {
                ["servers"] = dnsServers,
                ["rules"] = dnsRules,
                ["final"] = "dns-remote",
                ["strategy"] = "ipv4_only",
            },
            ["inbounds"] = inbounds,
            ["outbounds"] = outbounds,
            ["route"] = new JsonObject
            {
                ["rules"] = new JsonArray
                {
                    new JsonObject { ["action"] = "sniff" },
                    new JsonObject { ["protocol"] = "dns", ["action"] = "hijack-dns" },
                    new JsonObject { ["port"] = 53, ["action"] = "hijack-dns" },
                    new JsonObject { ["inbound"] = new JsonArray("probe-in"), ["action"] = "route", ["outbound"] = ProxyTag },
                    // The app's own API calls and latency probes go direct (as in the extension's PAC).
                    new JsonObject { ["process_name"] = new JsonArray(o.AppProcessName), ["action"] = "route", ["outbound"] = DirectTag },
                    // The upstream engines' own connections to the Windscribe servers.
                    new JsonObject { ["process_path_regex"] = new JsonArray(ExactPathRegex(o.EnginePath)), ["action"] = "route", ["outbound"] = DirectTag },
                    new JsonObject { ["ip_is_private"] = true, ["action"] = "route", ["outbound"] = DirectTag },
                    // HTTPS proxies carry TCP only: refuse UDP so nothing leaks (QUIC falls back to TCP).
                    new JsonObject { ["network"] = "udp", ["action"] = "reject" },
                },
                ["final"] = ProxyTag,
                ["auto_detect_interface"] = true,
                ["find_process"] = true,
                // Names sing-box must resolve itself (e.g. the app's direct traffic) get real answers.
                ["default_domain_resolver"] = "dns-remote",
            },
        };

        var experimental = new JsonObject
        {
            // Keep the name ↔ stand-in address table across engine restarts, so apps that cached an
            // address keep working after the supervisor restarts sing-box.
            ["cache_file"] = new JsonObject { ["enabled"] = true, ["store_fakeip"] = true },
        };
        if (ClashApi(o.ClashApiPort, o.ClashApiSecret) is { } api) experimental["clash_api"] = api;
        root["experimental"] = experimental;
        return root;
    }

    static JsonObject? ClashApi(int port, string? secret) => port > 0
        ? new JsonObject { ["external_controller"] = $"127.0.0.1:{port}", ["secret"] = secret ?? "" }
        : null;

    static JsonObject Log(string? path)
    {
        var log = new JsonObject { ["level"] = "info", ["timestamp"] = true };
        if (!string.IsNullOrEmpty(path)) log["output"] = path;
        return log;
    }
}
