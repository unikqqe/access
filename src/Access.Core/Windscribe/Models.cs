using System.Text;
using System.Text.Json.Nodes;

namespace Access.Core.Windscribe;

public sealed record CaptchaChallenge(int Top, string BackgroundPngBase64, string SliderPngBase64);

/// <summary>Slider movement samples (last ≤50 points), as the extension sends them.</summary>
public sealed record CaptchaTrail(IReadOnlyList<int> X, IReadOnlyList<int> Y);

public sealed record AuthTokenResult(string? Token, CaptchaChallenge? Captcha)
{
    public static AuthTokenResult FromJson(JsonNode? data)
    {
        var token = data?["token"]?.ToString();
        CaptchaChallenge? captcha = null;
        var c = data?["captcha"];
        if (c is JsonObject co && co["background"] != null && co["slider"] != null)
            captcha = new CaptchaChallenge(
                Json.Int(co["top"]) ?? 0,
                co["background"]!.ToString(),
                co["slider"]!.ToString());
        return new AuthTokenResult(token, captcha);
    }
}

public sealed record SessionInfo(
    string SessionAuthHash,
    string Username,
    bool IsPremium,
    string? LocHash,
    long TrafficUsed,
    long TrafficMax,
    IReadOnlyList<string>? Alc)
{
    public static SessionInfo FromJson(JsonNode? d) => new(
        d?["session_auth_hash"]?.ToString() ?? "",
        d?["username"]?.ToString() ?? "",
        (Json.Int(d?["is_premium"]) ?? 0) != 0,
        d?["loc_hash"]?.ToString(),
        Json.Long(d?["traffic_used"]) ?? 0,
        Json.Long(d?["traffic_max"]) ?? -1,
        d?["alc"] is JsonArray a ? a.Select(x => x?.ToString() ?? "").Where(x => x.Length > 0).ToList() : null);

    /// <summary>Windscribe reports -1 for unlimited.</summary>
    public bool Unlimited => TrafficMax < 0;
}

public sealed record ProxyCredentials(string Username, string Password)
{
    /// <summary>The API returns both fields base64-encoded; the extension decodes them with atob().</summary>
    public static ProxyCredentials FromApi(JsonNode? data)
    {
        var u = data?["username"]?.ToString();
        var p = data?["password"]?.ToString();
        if (string.IsNullOrEmpty(u) || string.IsNullOrEmpty(p))
            throw new WindscribeApiException("ServerCredentials response had no username/password.");
        return new ProxyCredentials(DecodeB64(u), DecodeB64(p));
    }

    static string DecodeB64(string s) => Encoding.UTF8.GetString(Convert.FromBase64String(s));
}

public sealed record ProxyHost(string Hostname, int Weight);

/// <summary>A "data center" (city) inside a country location; this is what you connect to.</summary>
public sealed record DataCenter(int Id, string City, string Nick, bool ProOnly, string? Gps, IReadOnlyList<ProxyHost> Hosts)
{
    public string DisplayName => string.IsNullOrEmpty(Nick) ? City : $"{City} – {Nick}";

    public const int MaxTunnelHosts = 4;

    /// <summary>
    /// The hosts the tunnel uses for this data center (highest weight first). Pings measure exactly
    /// these, so the number shown is for the servers you'd actually connect to.
    /// </summary>
    public IReadOnlyList<string> TunnelHostnames =>
        Hosts.OrderByDescending(h => h.Weight).Select(h => h.Hostname).Take(MaxTunnelHosts).ToList();
}

public sealed record Location(int Id, string Name, string CountryCode, bool PremiumOnly, IReadOnlyList<DataCenter> DataCenters);

public static class ServerListParser
{
    public static IReadOnlyList<Location> Parse(JsonNode? data)
    {
        var result = new List<Location>();
        if (data is not JsonArray arr) return result;
        foreach (var loc in arr.OfType<JsonObject>())
        {
            var dcs = new List<DataCenter>();
            if (loc["groups"] is JsonArray groups)
                foreach (var g in groups.OfType<JsonObject>())
                {
                    var hosts = new List<ProxyHost>();
                    if (g["hosts"] is JsonArray ha)
                        foreach (var h in ha.OfType<JsonObject>())
                        {
                            var hn = h["hostname"]?.ToString();
                            if (!string.IsNullOrWhiteSpace(hn)) hosts.Add(new ProxyHost(hn, Json.Int(h["weight"]) ?? 1));
                        }
                    if (hosts.Count == 0) continue; // empty / offline data center
                    dcs.Add(new DataCenter(
                        Json.Int(g["id"]) ?? 0,
                        g["city"]?.ToString() ?? "",
                        g["nick"]?.ToString() ?? "",
                        (Json.Int(g["pro"]) ?? 0) != 0,
                        g["gps"]?.ToString(),
                        hosts));
                }
            if (dcs.Count == 0) continue;
            result.Add(new Location(
                Json.Int(loc["id"]) ?? 0,
                loc["name"]?.ToString() ?? "",
                loc["country_code"]?.ToString() ?? "",
                (Json.Int(loc["premium_only"]) ?? 0) != 0,
                dcs));
        }
        return result.OrderBy(l => l.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }
}

static class Json
{
    public static int? Int(JsonNode? n) => Long(n) is long l ? (int)l : null;

    public static long? Long(JsonNode? n)
    {
        if (n is not JsonValue v) return null;
        if (v.TryGetValue<long>(out var l)) return l;
        if (v.TryGetValue<int>(out var i)) return i;
        if (v.TryGetValue<double>(out var d)) return (long)d;
        if (v.TryGetValue<bool>(out var b)) return b ? 1 : 0;
        if (v.TryGetValue<string>(out var s) && long.TryParse(s, out var p)) return p;
        return null;
    }
}
