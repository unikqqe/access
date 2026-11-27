using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Access.Core.Windscribe;

/// <summary>
/// Client for the Windscribe API, mirroring what the Windscribe browser extension (v4.3.x) does:
/// api.{domain}/... for account calls, assets.{domain}/... for the server list, with domain
/// fallback windscribe.com → totallyacdn.com → TXT record of dynamic-api-host.windscribe.com.
/// All calls bypass any system proxy (and are routed direct by the tunnel's process rule).
/// </summary>
public sealed class WindscribeApi : IDisposable
{
    public const string ClientAuthSalt = "952b4412f002315aa50751032fcaab03";
    public const string SecureTokenSalt = "if_you_copy_this_you_might_die_a_painful_death";
    static readonly string[] StaticDomains = { "windscribe.com", "totallyacdn.com" };
    const string DynamicHostRecord = "dynamic-api-host.windscribe.com";

    readonly HttpClient _http;
    readonly Func<long> _clock;
    string? _workingDomain;

    readonly string? _domainCachePath;

    /// <param name="domainCachePath">File remembering the last API domain that worked (windscribe.com is blocked on some networks).</param>
    public WindscribeApi(HttpMessageHandler? handler = null, Func<long>? unixClock = null, string? domainCachePath = null)
    {
        _domainCachePath = domainCachePath;
        try { if (domainCachePath != null && File.Exists(domainCachePath)) _workingDomain = File.ReadAllText(domainCachePath).Trim() is { Length: > 0 } d ? d : null; }
        catch (IOException) { }
        handler ??= new SocketsHttpHandler
        {
            UseProxy = false,
            ConnectTimeout = TimeSpan.FromSeconds(6),
            AutomaticDecompression = DecompressionMethods.All,
        };
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
        _clock = unixClock ?? (() => DateTimeOffset.UtcNow.ToUnixTimeSeconds());
    }

    public string? WorkingDomain => _workingDomain;

    // ---------- signing (matches the extension's `oi` helper) ----------

    public static string ClientAuthHash(long time) =>
        Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(ClientAuthSalt + time))).ToLowerInvariant();

    public static string SecureTokenSignature(string? token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes((token ?? "") + SecureTokenSalt))).ToLowerInvariant();

    /// <summary>Builds "{path}?platform=chrome&time=T[&client_auth_hash=H]" like the extension.</summary>
    public static string SignedPath(string path, long time, bool authenticated, IEnumerable<KeyValuePair<string, string>>? extra = null)
    {
        var sb = new StringBuilder(path).Append("?platform=chrome&time=").Append(time);
        if (!authenticated) sb.Append("&client_auth_hash=").Append(ClientAuthHash(time));
        if (extra != null)
            foreach (var (k, v) in extra) sb.Append('&').Append(Uri.EscapeDataString(k)).Append('=').Append(Uri.EscapeDataString(v));
        return sb.ToString();
    }

    // ---------- public API ----------

    /// <summary>Step 1 of login. Returns a secure token and, if Windscribe wants one, a slider captcha.</summary>
    public async Task<AuthTokenResult> RequestAuthTokenAsync(string username, string password, CancellationToken ct = default)
    {
        var body = new JsonObject { ["username"] = username, ["password"] = password };
        var data = await CallAsync(HttpMethod.Post, t => SignedPath("AuthToken/login", t, false), body, null, false, ct);
        return AuthTokenResult.FromJson(data);
    }

    /// <summary>Step 2 of login. Creates a session and returns its data (incl. session_auth_hash).</summary>
    public async Task<SessionInfo> CreateSessionAsync(string username, string password, string? secureToken,
        int? captchaSolution = null, CaptchaTrail? captchaTrail = null, string? twoFactorCode = null, CancellationToken ct = default)
    {
        var body = new JsonObject
        {
            ["username"] = username,
            ["password"] = password,
            ["session_type_id"] = 2,
        };
        if (!string.IsNullOrEmpty(secureToken))
        {
            body["secure_token"] = secureToken;
            body["secure_token_sig"] = SecureTokenSignature(secureToken);
        }
        if (captchaSolution is int sol) body["captcha_solution"] = sol;
        if (captchaTrail is not null)
            body["captcha_trail"] = new JsonObject
            {
                ["x"] = new JsonArray(captchaTrail.X.Select(v => (JsonNode)v).ToArray()),
                ["y"] = new JsonArray(captchaTrail.Y.Select(v => (JsonNode)v).ToArray()),
            };
        if (!string.IsNullOrEmpty(twoFactorCode)) body["2fa_code"] = twoFactorCode;

        var data = await CallAsync(HttpMethod.Post, t => SignedPath("Session", t, false), body, null, false, ct);
        return SessionInfo.FromJson(data);
    }

    /// <summary>Refreshes session data (traffic used, premium status, loc_hash).</summary>
    public async Task<SessionInfo> GetSessionAsync(string sessionAuthHash, CancellationToken ct = default)
    {
        var data = await CallAsync(HttpMethod.Get, t => SignedPath("Session", t, true), null, sessionAuthHash, false, ct);
        var s = SessionInfo.FromJson(data);
        return s with { SessionAuthHash = string.IsNullOrEmpty(s.SessionAuthHash) ? sessionAuthHash : s.SessionAuthHash };
    }

    public async Task DeleteSessionAsync(string sessionAuthHash, CancellationToken ct = default)
    {
        try { await CallAsync(HttpMethod.Delete, t => SignedPath("Session", t, true), new JsonObject { ["session_type_id"] = 2 }, sessionAuthHash, false, ct); }
        catch (WindscribeApiException) { /* already gone */ }
    }

    /// <summary>Proxy username/password (decoded from base64), as used for the 407 challenge.</summary>
    public async Task<ProxyCredentials> GetServerCredentialsAsync(string sessionAuthHash, CancellationToken ct = default)
    {
        var data = await CallAsync(HttpMethod.Get, t => SignedPath("ServerCredentials", t, true), null, sessionAuthHash, false, ct);
        return ProxyCredentials.FromApi(data);
    }

    public async Task<IReadOnlyList<Location>> GetServerListAsync(SessionInfo session, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(session.LocHash)) throw new WindscribeApiException("No loc_hash in session; sign in again.");
        var path = $"serverlist/chrome/{(session.IsPremium ? 1 : 0)}/{session.LocHash}";
        if (session.Alc is { Count: > 0 }) path += "?alc=" + string.Join(",", session.Alc);
        var data = await CallAsync(HttpMethod.Get, _ => path, null, null, true, ct);
        return ServerListParser.Parse(data);
    }

    // ---------- transport ----------

    async Task<JsonNode?> CallAsync(HttpMethod method, Func<long, string> pathFactory, JsonNode? body,
        string? bearer, bool assets, CancellationToken ct)
    {
        var candidates = new List<string>();
        if (_workingDomain != null) candidates.Add(_workingDomain);
        candidates.AddRange(StaticDomains.Where(d => d != _workingDomain));

        Exception? last = null;
        foreach (var domain in candidates)
        {
            try { return await SendOnceAsync(domain, method, pathFactory, body, bearer, assets, ct); }
            catch (WindscribeApiException) { throw; } // the API answered: don't retry elsewhere
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException && !ct.IsCancellationRequested) { last = ex; }
        }
        try
        {
            var dyn = await ResolveDynamicDomainAsync(ct);
            if (dyn != null && !candidates.Contains(dyn))
                return await SendOnceAsync(dyn, method, pathFactory, body, bearer, assets, ct);
        }
        catch (WindscribeApiException) { throw; }
        catch (Exception ex) when (!ct.IsCancellationRequested) { last = ex; }

        throw new WindscribeApiException("Can't reach the Windscribe API (all domains failed): " + last?.Message, inner: last);
    }

    async Task<JsonNode?> SendOnceAsync(string domain, HttpMethod method, Func<long, string> pathFactory, JsonNode? body,
        string? bearer, bool assets, CancellationToken ct)
    {
        var host = (assets ? "assets." : "api.") + domain;
        using var req = new HttpRequestMessage(method, $"https://{host}/{pathFactory(_clock())}");
        if (bearer != null) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        if (body != null)
            // The extension sends JSON.stringify(body) via fetch with no explicit content type.
            req.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "text/plain");

        using var resp = await _http.SendAsync(req, ct);
        var text = await resp.Content.ReadAsStringAsync(ct);
        JsonNode? json;
        try { json = JsonNode.Parse(text); }
        catch (JsonException) when ((int)resp.StatusCode >= 500) { throw new HttpRequestException($"HTTP {(int)resp.StatusCode} from {host}"); }

        if (json is JsonObject o && o.TryGetPropertyValue("errorCode", out var code) && code != null)
        {
            var msg = o["errorMessage"]?.GetValue<string>() ?? "Unknown error";
            var desc = o["errorDescription"]?.ToString();
            throw new WindscribeApiException(msg, code.ToString(), desc);
        }
        if (_workingDomain != domain)
        {
            _workingDomain = domain;
            try { if (_domainCachePath != null) { Directory.CreateDirectory(Path.GetDirectoryName(_domainCachePath)!); File.WriteAllText(_domainCachePath, domain); } }
            catch (IOException) { }
        }
        if (json is JsonObject ok && ok.TryGetPropertyValue("data", out var data)) return data;
        if (!resp.IsSuccessStatusCode) throw new WindscribeApiException($"HTTP {(int)resp.StatusCode} from {host}");
        return json;
    }

    async Task<string?> ResolveDynamicDomainAsync(CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, $"https://1.1.1.1/dns-query?name={DynamicHostRecord}&type=TXT");
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/dns-json"));
        using var resp = await _http.SendAsync(req, ct);
        var json = JsonNode.Parse(await resp.Content.ReadAsStringAsync(ct));
        var txt = json?["Answer"]?[0]?["data"]?.GetValue<string>();
        return string.IsNullOrEmpty(txt) ? null : txt.Trim('"');
    }

    public void Dispose() => _http.Dispose();
}

public sealed class WindscribeApiException : Exception
{
    public string? ErrorCode { get; }
    public string? Description { get; }
    public WindscribeApiException(string message, string? errorCode = null, string? description = null, Exception? inner = null)
        : base(message, inner) { ErrorCode = errorCode; Description = description; }
}
