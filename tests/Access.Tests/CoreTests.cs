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
    static SingBoxOptions Opts(TunnelMode mode, int hosts) => new()
    {
        Hosts = Enumerable.Range(1, hosts).Select(i => new ResolvedHost($"h{i}.totallyacdn.com", $"203.0.113.{i}")).ToList(),
        Credentials = new ProxyCredentials("u", "p"),
        Mode = mode,
        ClashApiPort = mode == TunnelMode.FullTun ? 29090 : 0,
        ClashApiSecret = "s",
    };

    [Fact]
    public void Full_config_has_killswitch_shape()
    {
        var n = SingBoxConfig.BuildNode(Opts(TunnelMode.FullTun, 2));
        var tun = n["inbounds"]![0]!;
        Assert.Equal("tun", tun["type"]!.GetValue<string>());
        Assert.True(tun["strict_route"]!.GetValue<bool>());
        Assert.Equal("proxy", n["route"]!["final"]!.GetValue<string>());
        var urltest = n["outbounds"]!.AsArray().Single(o => o!["type"]!.GetValue<string>() == "urltest");
        Assert.DoesNotContain("direct", urltest!["outbounds"]!.AsArray().Select(x => x!.GetValue<string>()));
        Assert.Contains(n["route"]!["rules"]!.AsArray(), r => r!["network"]?.GetValue<string>() == "udp" && r["action"]!.GetValue<string>() == "reject");
        var http = n["outbounds"]![0]!;
        Assert.Equal("h1.totallyacdn.com", http["tls"]!["server_name"]!.GetValue<string>());
        Assert.Equal("203.0.113.1", http["server"]!.GetValue<string>());
    }

    [Theory]
    [InlineData(TunnelMode.FullTun, 1)]
    [InlineData(TunnelMode.FullTun, 3)]
    [InlineData(TunnelMode.ProbeOnly, 1)]
    [InlineData(TunnelMode.ProbeOnly, 2)]
    public void Generated_config_passes_singbox_check(TunnelMode mode, int hosts)
    {
        var exe = Path.Combine(RepoRoot(), "engine", "sing-box.exe");
        Assert.True(File.Exists(exe), "engine/sing-box.exe missing");
        var path = Path.Combine(Path.GetTempPath(), $"access-cfg-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(path, SingBoxConfig.Build(Opts(mode, hosts)));
            var p = Process.Start(new ProcessStartInfo(exe, $"check -c \"{path}\"")
            { RedirectStandardError = true, RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true })!;
            var err = p.StandardError.ReadToEnd() + p.StandardOutput.ReadToEnd();
            p.WaitForExit();
            Assert.True(p.ExitCode == 0, err);
            Assert.DoesNotContain("deprecated", err, StringComparison.OrdinalIgnoreCase);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Dns_uses_fake_ips_but_keeps_real_answers_where_needed()
    {
        var o = Opts(TunnelMode.FullTun, 1) with { RealDnsDomains = new[] { "windscribe.com" } };
        var dns = SingBoxConfig.BuildNode(o)["dns"]!;
        var fake = dns["servers"]!.AsArray().Single(s => s!["type"]!.GetValue<string>() == "fakeip")!;
        Assert.Equal(SingBoxConfig.FakeIpRange, fake["inet4_range"]!.GetValue<string>());
        var rules = dns["rules"]!.AsArray();
        var real = rules.Single(r => r!["domain_suffix"] != null)!;
        var suffixes = real["domain_suffix"]!.AsArray().Select(x => x!.GetValue<string>()).ToList();
        Assert.Contains("msftncsi.com", suffixes);
        Assert.Contains("windscribe.com", suffixes);
        Assert.Contains("totallyacdn.com", suffixes); // the proxy hosts themselves
        Assert.Equal("dns-remote", real["server"]!.GetValue<string>());
        // Real-answer rule must come before the fake-IP rule.
        var fakeRule = rules.Single(r => r!["server"]?.GetValue<string>() == "dns-fake")!;
        Assert.True(rules.IndexOf(real) < rules.IndexOf(fakeRule));
        Assert.Equal("dns-remote", SingBoxConfig.BuildNode(o)["route"]!["default_domain_resolver"]!.GetValue<string>());
    }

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
