using System.Diagnostics;
using System.Text.Json.Nodes;
using Access.Core.Storage;
using Access.Core.Tunnel;
using Access.Core.Windscribe;

namespace Access.Tests;

public class SigningTests
{
    [Fact]
    public void ClientAuthHash_is_md5_of_salt_plus_time()
    {
        // md5("952b4412f002315aa50751032fcaab03" + "1700000000")
        var expected = Convert.ToHexString(System.Security.Cryptography.MD5.HashData(
            System.Text.Encoding.UTF8.GetBytes("952b4412f002315aa50751032fcaab031700000000"))).ToLowerInvariant();
        Assert.Equal(expected, WindscribeApi.ClientAuthHash(1700000000));
        Assert.Equal(32, expected.Length);
    }

    [Fact]
    public void SignedPath_adds_hash_only_when_unauthenticated()
    {
        var unauth = WindscribeApi.SignedPath("Session", 123, authenticated: false);
        var auth = WindscribeApi.SignedPath("ServerCredentials", 123, authenticated: true);
        Assert.StartsWith("Session?platform=chrome&time=123&client_auth_hash=", unauth);
        Assert.Equal("ServerCredentials?platform=chrome&time=123", auth);
    }

    [Fact]
    public void SecureTokenSignature_handles_null_token()
    {
        Assert.Equal(WindscribeApi.SecureTokenSignature(""), WindscribeApi.SecureTokenSignature(null));
        Assert.Equal(64, WindscribeApi.SecureTokenSignature("abc").Length);
    }
}

public class ParsingTests
{
    [Fact]
    public void ServerCredentials_are_base64_decoded()
    {
        var c = ProxyCredentials.FromApi(JsonNode.Parse("""{"username":"dXNlcg==","password":"cGFzcw=="}"""));
        Assert.Equal("user", c.Username);
        Assert.Equal("pass", c.Password);
    }

    [Fact]
    public void ServerList_parses_locations_and_skips_empty_groups()
    {
        var json = JsonNode.Parse("""
        [
          {"id":7,"name":"Canada East","country_code":"CA","premium_only":0,"groups":[
            {"id":71,"city":"Montreal","nick":"Expo 67","pro":0,"gps":"45.5,-73.5","hosts":[{"hostname":"ca-001.totallyacdn.com","weight":1},{"hostname":"ca-002.totallyacdn.com"}]},
            {"id":72,"city":"Toronto","nick":"Comfort Zone","pro":1,"hosts":[]}
          ]},
          {"id":8,"name":"Atlantis","country_code":"AQ","groups":[]}
        ]
        """);
        var locs = ServerListParser.Parse(json);
        var ca = Assert.Single(locs);
        var dc = Assert.Single(ca.DataCenters);
        Assert.Equal("Montreal – Expo 67", dc.DisplayName);
        Assert.Equal(2, dc.Hosts.Count);
    }

    [Fact]
    public void Session_parses_strings_and_numbers()
    {
        var s = SessionInfo.FromJson(JsonNode.Parse("""{"session_auth_hash":"h","username":"u","is_premium":"1","loc_hash":"lh","traffic_used":"1024","traffic_max":-1}"""));
        Assert.True(s.IsPremium);
        Assert.Equal(1024, s.TrafficUsed);
        Assert.True(s.Unlimited);
    }

    [Fact]
    public void AuthToken_detects_captcha()
    {
        var r = AuthTokenResult.FromJson(JsonNode.Parse("""{"token":"t","captcha":{"top":40,"background":"AA==","slider":"AA=="}}"""));
        Assert.Equal("t", r.Token);
        Assert.Equal(40, r.Captcha!.Top);
        Assert.Null(AuthTokenResult.FromJson(JsonNode.Parse("""{"token":"t"}""")).Captcha);
    }
}

public class SecretStoreTests
{
    [Fact]
    public void Dpapi_round_trip()
    {
        var path = Path.Combine(Path.GetTempPath(), $"access-test-{Guid.NewGuid():N}.bin");
        try
        {
            var store = new SecretStore(path);
            var s = new StoredSecrets("me", "hash", "pu", "pp");
            store.Save(s);
            Assert.DoesNotContain("SessionAuthHash", File.ReadAllText(path)); // encrypted, not plaintext JSON
            Assert.Equal(s, store.Load());
            store.Clear();
            Assert.Null(store.Load());
        }
        finally { File.Delete(path); }
    }
}

public class SingBoxConfigTests
{
    const string Engine = @"C:\Program Files\Access (x64)\engine\sing-box.exe";

    static SingBoxOptions Opts(int hosts) => new()
    {
        Hosts = Enumerable.Range(1, hosts).Select(i => new ResolvedHost($"h{i}.totallyacdn.com", $"203.0.113.{i}")).ToList(),
        Credentials = new ProxyCredentials("u", "p"),
        ListenPort = 28101,
        ListenUsername = "access",
        ListenPassword = "slot-secret",
        ClashApiPort = 29091,
        ClashApiSecret = "s",
    };

    static FrontOptions Front(string? directDns = "192.168.1.1", int active = 0) => new()
    {
        SlotPorts = new[] { 28101, 28102 },
        SlotUsername = "access",
        SlotPassword = "slot-secret",
        ActiveSlot = active,
        EnginePath = Engine,
        ClashApiPort = 29090,
        ClashApiSecret = "s",
        ProxyHosts = new[] { "us-east-001.totallyacdn.com" },
        RealDnsDomains = new[] { "totallyacdn.com" },
        DirectDnsServer = directDns,
    };

    static IEnumerable<JsonNode> Outbounds(JsonObject n) => n["outbounds"]!.AsArray().Select(o => o!);

    [Fact]
    public void Front_config_has_killswitch_shape()
    {
        var n = SingBoxConfig.BuildFrontNode(Front(active: 1));
        var tun = n["inbounds"]![0]!;
        Assert.Equal("tun", tun["type"]!.GetValue<string>());
        Assert.True(tun["strict_route"]!.GetValue<bool>());
        Assert.Equal("proxy", n["route"]!["final"]!.GetValue<string>());
        // The only way out is a selector over the two local slots: never direct.
        var selector = Outbounds(n).Single(o => o["tag"]!.GetValue<string>() == "proxy");
        Assert.Equal("selector", selector["type"]!.GetValue<string>());
        Assert.Equal(SingBoxConfig.SlotTags, selector["outbounds"]!.AsArray().Select(x => x!.GetValue<string>()));
        Assert.Equal("slot-b", selector["default"]!.GetValue<string>());
        Assert.True(selector["interrupt_exist_connections"]!.GetValue<bool>());
        var slots = Outbounds(n).Where(o => o["type"]!.GetValue<string>() == "socks").ToList();
        Assert.Equal(new[] { 28101, 28102 }, slots.Select(o => o["server_port"]!.GetValue<int>()));
        Assert.All(slots, o => Assert.Equal("127.0.0.1", o["server"]!.GetValue<string>()));
        Assert.All(slots, o => Assert.Equal("slot-secret", o["password"]!.GetValue<string>()));
        var rules = n["route"]!["rules"]!.AsArray();
        Assert.Contains(rules, r => r!["network"]?.GetValue<string>() == "udp" && r["action"]!.GetValue<string>() == "reject");
        // The upstream engines' own connections to Windscribe go direct instead of looping into the tunnel.
        var engineRule = rules.Single(r => r!["process_path_regex"] != null)!;
        Assert.Equal("direct", engineRule["outbound"]!.GetValue<string>());
    }

    [Fact]
    public void Upstream_config_listens_locally_with_auth_and_never_goes_direct()
    {
        var n = SingBoxConfig.BuildNode(Opts(2));
        var listener = n["inbounds"]!.AsArray().Single()!;
        Assert.Equal("127.0.0.1", listener["listen"]!.GetValue<string>());
        Assert.Equal(28101, listener["listen_port"]!.GetValue<int>());
        Assert.Equal("slot-secret", listener["users"]![0]!["password"]!.GetValue<string>());
        Assert.DoesNotContain(Outbounds(n), o => o["type"]!.GetValue<string>() == "direct");
        var urltest = Outbounds(n).Single(o => o["type"]!.GetValue<string>() == "urltest");
        Assert.Equal("proxy", urltest["tag"]!.GetValue<string>());
        Assert.Equal("proxy", n["route"]!["final"]!.GetValue<string>());
        var http = Outbounds(n).First();
        Assert.Equal("h1.totallyacdn.com", http["tls"]!["server_name"]!.GetValue<string>());
        Assert.Equal("203.0.113.1", http["server"]!.GetValue<string>());
        Assert.Null(n["dns"]);
    }

    public static TheoryData<string, string> Configs() => new()
    {
        { "front", SingBoxConfig.BuildFront(Front()) },
        { "front without direct DNS", SingBoxConfig.BuildFront(Front(directDns: null)) },
        { "upstream, 1 host", SingBoxConfig.Build(Opts(1)) },
        { "upstream, 3 hosts", SingBoxConfig.Build(Opts(3)) },
        { "upstream without auth", SingBoxConfig.Build(Opts(2) with { ListenUsername = null, ListenPassword = null, ClashApiPort = 0 }) },
    };

    [Theory]
    [MemberData(nameof(Configs))]
    public void Generated_config_passes_singbox_check(string name, string json)
    {
        var exe = Path.Combine(RepoRoot(), "engine", "sing-box.exe");
        Assert.True(File.Exists(exe), "engine/sing-box.exe missing");
        var path = Path.Combine(Path.GetTempPath(), $"access-cfg-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(path, json);
            var p = Process.Start(new ProcessStartInfo(exe, $"check -c \"{path}\"")
            { RedirectStandardError = true, RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true })!;
            var err = p.StandardError.ReadToEnd() + p.StandardOutput.ReadToEnd();
            p.WaitForExit();
            Assert.True(p.ExitCode == 0, name + ": " + err);
            Assert.DoesNotContain("deprecated", err, StringComparison.OrdinalIgnoreCase);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Dns_uses_fake_ips_but_keeps_real_answers_where_needed()
    {
        var o = Front() with { RealDnsDomains = new[] { "totallyacdn.com", "example.net" } };
        var dns = SingBoxConfig.BuildFrontNode(o)["dns"]!;
        var fake = dns["servers"]!.AsArray().Single(s => s!["type"]!.GetValue<string>() == "fakeip")!;
        Assert.Equal(SingBoxConfig.FakeIpRange, fake["inet4_range"]!.GetValue<string>());
        var rules = dns["rules"]!.AsArray();
        var fakeRule = rules.Single(r => r!["server"]?.GetValue<string>() == "dns-fake")!;

        // The proxy servers' own names come from the network's resolver, so a new server can be found
        // even when the current one is down. Only those exact names: the API under the same domain doesn't.
        var proxy = rules.Single(r => r!["server"]?.GetValue<string>() == "dns-direct")!;
        Assert.Null(proxy["domain_suffix"]);
        Assert.Equal(new[] { "us-east-001.totallyacdn.com" }, proxy["domain"]!.AsArray().Select(x => x!.GetValue<string>()));
        var direct = dns["servers"]!.AsArray().Single(s => s!["tag"]!.GetValue<string>() == "dns-direct")!;
        Assert.Equal("192.168.1.1", direct["server"]!.GetValue<string>());
        Assert.Null(direct["detour"]);

        var remote = rules.Single(r => r!["server"]?.GetValue<string>() == "dns-remote")!;
        var suffixes = remote["domain_suffix"]!.AsArray().Select(x => x!.GetValue<string>()).ToList();
        Assert.Contains("msftncsi.com", suffixes);
        Assert.Contains("totallyacdn.com", suffixes);
        Assert.Contains("example.net", suffixes);
        // Real-answer rules must come before the fake-IP rule.
        Assert.True(rules.IndexOf(proxy) < rules.IndexOf(fakeRule));
        Assert.True(rules.IndexOf(remote) < rules.IndexOf(fakeRule));
        Assert.Equal("dns-remote", SingBoxConfig.BuildFrontNode(o)["route"]!["default_domain_resolver"]!.GetValue<string>());
    }

    [Fact]
    public void Without_a_network_resolver_proxy_names_resolve_through_the_proxy()
    {
        var dns = SingBoxConfig.BuildFrontNode(Front(directDns: null))["dns"]!;
        Assert.DoesNotContain(dns["servers"]!.AsArray(), s => s!["tag"]!.GetValue<string>() == "dns-direct");
        var proxy = dns["rules"]!.AsArray().Single(r => r!["domain"] != null)!;
        Assert.Contains("us-east-001.totallyacdn.com", proxy["domain"]!.AsArray().Select(x => x!.GetValue<string>()));
        Assert.Equal("dns-remote", proxy["server"]!.GetValue<string>());
    }

    [Fact]
    public void ExactPathRegex_matches_only_that_path_in_any_case()
    {
        var re = new System.Text.RegularExpressions.Regex(SingBoxConfig.ExactPathRegex(Engine)[4..], System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        Assert.StartsWith("(?i)^", SingBoxConfig.ExactPathRegex(Engine));
        Assert.Matches(re, Engine);
        Assert.Matches(re, Engine.ToUpperInvariant());
        Assert.DoesNotMatch(re, Engine.Replace("sing-box.exe", "sing-boxXexe"));
        Assert.DoesNotMatch(re, @"C:\evil\" + Engine);
    }

    [Fact]
    public void Front_requires_two_slots() =>
        Assert.Throws<ArgumentException>(() => SingBoxConfig.BuildFrontNode(Front() with { SlotPorts = new[] { 1 } }));

    [Theory]
    [InlineData("us-central-001.totallyacdn.com", "totallyacdn.com")]
    [InlineData("windscribe.com", "windscribe.com")]
    [InlineData("a.b.example.org.", "example.org")]
    public void ParentDomain_keeps_last_two_labels(string host, string expected) =>
        Assert.Equal(expected, SingBoxConfig.ParentDomain(host));

    static string RepoRoot()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d != null && !File.Exists(Path.Combine(d.FullName, "Access.sln"))) d = d.Parent;
        return d!.FullName;
    }
}

public class StaleConnectionTests
{
    static readonly System.Net.IPAddress Tun = System.Net.IPAddress.Parse(SingBoxConfig.TunAddressV4);
    static readonly HashSet<int> Keep = new() { 100, 200 };

    static TcpConnection Conn(string local, string remote, int pid = 42, int state = TcpConnection.Established) =>
        new(state, System.Net.IPAddress.Parse(local), 50000, System.Net.IPAddress.Parse(remote), 443, pid);

    [Fact]
    public void Resets_internet_connections_opened_on_wifi() =>
        Assert.True(StaleConnections.ShouldReset(Conn("192.168.1.20", "13.107.42.14"), Tun, Keep));

    [Theory]
    [InlineData("172.19.0.1", "13.107.42.14", 42, TcpConnection.Established)]   // already in the tunnel
    [InlineData("192.168.1.20", "13.107.42.14", 100, TcpConnection.Established)] // sing-box / our own process
    [InlineData("192.168.1.20", "192.168.1.1", 42, TcpConnection.Established)]   // LAN
    [InlineData("127.0.0.1", "127.0.0.1", 42, TcpConnection.Established)]        // loopback
    [InlineData("192.168.1.20", "13.107.42.14", 42, 2)]                          // LISTEN, not established
    public void Leaves_other_connections_alone(string local, string remote, int pid, int state) =>
        Assert.False(StaleConnections.ShouldReset(Conn(local, remote, pid, state), Tun, Keep));
}

public class HostSelectionTests
{
    [Fact]
    public void Ping_and_tunnel_use_the_same_top_weighted_hosts()
    {
        var dc = new DataCenter(1, "X", "", false, null, new[]
        {
            new ProxyHost("a", 1), new ProxyHost("b", 5), new ProxyHost("c", 3),
            new ProxyHost("d", 5), new ProxyHost("e", 1), new ProxyHost("f", 4),
        });
        Assert.Equal(new[] { "b", "d", "f", "c" }, dc.TunnelHostnames);
    }
}

public class ServerSortTests
{
    sealed record Server(string Name, int? Ping, int Index);

    static readonly Server[] List =
    {
        new("Germany", 80, 0),
        new("canada", null, 1),
        new("Austria", 40, 2),
        new("Brazil", 40, 3),
        new("Denmark", null, 4),
    };

    static string[] Sorted(ServerSortMode mode) =>
        List.OrderBy(s => s, ServerSort.Comparer<Server>(mode, s => s.Name, s => s.Ping, s => s.Index)).Select(s => s.Name).ToArray();

    [Fact]
    public void Default_keeps_windscribes_order() =>
        Assert.Equal(new[] { "Germany", "canada", "Austria", "Brazil", "Denmark" }, Sorted(ServerSortMode.Default));

    [Fact]
    public void Ping_is_fastest_first_with_unmeasured_last_and_ties_by_name() =>
        Assert.Equal(new[] { "Austria", "Brazil", "Germany", "canada", "Denmark" }, Sorted(ServerSortMode.Ping));

    [Fact]
    public void Name_sorts_ignore_case() =>
        Assert.Equal(new[] { "Austria", "Brazil", "canada", "Denmark", "Germany" }, Sorted(ServerSortMode.NameAscending));

    [Fact]
    public void Name_descending_is_reverse_alphabetical() =>
        Assert.Equal(new[] { "Germany", "Denmark", "canada", "Brazil", "Austria" }, Sorted(ServerSortMode.NameDescending));
}

public class RunStateTests
{
    [Fact]
    public void State_written_by_1_1_loads_as_a_single_engine_tunnel()
    {
        const string json = """{"Pid":1,"StartedUtc":"2026-01-01T00:00:00Z","ClashPort":2,"ClashSecret":"s","ProbePort":3,"Target":{"LocationName":"Canada East","CountryCode":"CA","DataCenterId":5,"DataCenterName":"Toronto","Hostnames":["h1"]}}""";
        var st = System.Text.Json.JsonSerializer.Deserialize<RunState>(json)!;
        Assert.False(st.IsSplit);
        Assert.Null(st.UpstreamPid);
        Assert.Equal(5, st.Target.DataCenterId);
    }

    [Fact]
    public void Two_engine_state_round_trips()
    {
        var st = new RunState(1, DateTime.UtcNow, 2, "s", 3, new ConnectTarget("L", "CA", 5, "D", new[] { "h1" }))
        {
            SlotPorts = new[] { 10, 11 }, SlotPassword = "pw", ActiveSlot = 1, UpstreamPid = 7, UpstreamApiPort = 12,
        };
        var json = System.Text.Json.JsonSerializer.Serialize(st);
        Assert.DoesNotContain("IsSplit", json);
        var back = System.Text.Json.JsonSerializer.Deserialize<RunState>(json)!;
        Assert.True(back.IsSplit);
        Assert.Equal(1, back.ActiveSlot);
        Assert.Equal(new[] { 10, 11 }, back.SlotPorts);
        Assert.Equal(7, back.UpstreamPid);
        Assert.Null(back.Hosts);
        var withHosts = System.Text.Json.JsonSerializer.Deserialize<RunState>(
            System.Text.Json.JsonSerializer.Serialize(st with { Hosts = new[] { new ResolvedHost("h1", "203.0.113.9") } }))!;
        Assert.Equal("203.0.113.9", withHosts.Hosts!.Single().Address);
    }
}
