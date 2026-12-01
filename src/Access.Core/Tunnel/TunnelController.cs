using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Access.Core.Storage;
using Access.Core.Windscribe;

namespace Access.Core.Tunnel;

public enum TunnelStatus
{
    Disconnected, Connecting, Connected,
    /// <summary>Tunnel up but the Windscribe server isn't answering: traffic is blocked (kill switch).</summary>
    Reconnecting,
    /// <summary>The engine itself is down while the user wants to be connected: traffic is going DIRECT.</summary>
    NotProtected,
    Disconnecting, Error,
}

public sealed record TrafficSample(long UploadTotal, long DownloadTotal, long UploadPerSec, long DownloadPerSec);

public sealed record ExitInfo(string Ip, string? City, string? Region, string? Country);

/// <summary>What is needed to (re)start the tunnel for one data center.</summary>
public sealed record ConnectTarget(string LocationName, string CountryCode, int DataCenterId, string DataCenterName, IReadOnlyList<string> Hostnames);

/// <summary>Persisted while connected so a relaunched UI can find and adopt a running sing-box.</summary>
public sealed record RunState(int Pid, DateTime StartedUtc, int ClashPort, string ClashSecret, int ProbePort, ConnectTarget Target);

/// <summary>
/// Owns the sing-box process. sing-box is started detached (not tied to the UI's lifetime) so that
/// if the UI crashes the tunnel — and therefore the kill switch — stays in place.
/// </summary>
public sealed class TunnelController : IDisposable
{
    readonly string _singBoxPath;
    readonly string _runDir = Path.Combine(AppPaths.DataDir, "run");
    readonly string _statePath;
    readonly HttpClient _local = new(new SocketsHttpHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(4) };
    readonly object _gate = new();

    Process? _proc;
    RunState? _state;
    ProxyCredentials? _creds;
    CancellationTokenSource? _supervisor;
    long _lastUp, _lastDown;
    DateTime _lastSampleUtc;
    bool _wantConnected;

    public TunnelStatus Status { get; private set; } = TunnelStatus.Disconnected;
    public ConnectTarget? CurrentTarget => _state?.Target;
    public string LogPath => Path.Combine(_runDir, "sing-box.log");
    public IReadOnlySet<string> KnownProxyHosts { get; set; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    // ---- read-only diagnostics (never expose secrets through these) ----
    public string EnginePath => _singBoxPath;
    public string RunDirectory => _runDir;
    public int? EnginePid => _state?.Pid;
    public DateTime? EngineStartedUtc => _state?.StartedUtc;
    public int? ProbePort => _state?.ProbePort;
    public int? ApiPort => _state?.ClashPort;
    /// <summary>Hosts sing-box was given for the current target, with the IPs they resolved to.</summary>
    public IReadOnlyList<string> ResolvedHosts { get; private set; } = Array.Empty<string>();
    public DateTime? LastHealthCheckUtc { get; private set; }
    public bool? LastHealthOk { get; private set; }
    public int EngineRestarts { get; private set; }
    public string? LastError { get; private set; }

    public event Action<TunnelStatus, string?>? StatusChanged;
    public event Action<TrafficSample>? Traffic;
    /// <summary>Raised when Edge is seen connecting to a Windscribe proxy host itself (extension still on).</summary>
    public event Action<bool>? EdgeDoubleProxy;
    public event Action<string>? Log;

    public TunnelController(string singBoxPath)
    {
        _singBoxPath = singBoxPath;
        _statePath = Path.Combine(_runDir, "state.json");
    }

    // ---------------- lifecycle ----------------

    /// <summary>If a sing-box from a previous UI session is still running, adopt it.</summary>
    public bool TryReattach(ProxyCredentials creds)
    {
        var st = LoadState();
        if (st == null) return false;
        try
        {
            var p = Process.GetProcessById(st.Pid);
            if (!p.ProcessName.Equals("sing-box", StringComparison.OrdinalIgnoreCase)) { DeleteState(); return false; }
            _proc = p; _state = st; _creds = creds; _wantConnected = true;
            SetStatus(TunnelStatus.Connected, "Reattached to the running tunnel.");
            StartSupervisor();
            return true;
        }
        catch (ArgumentException) { DeleteState(); return false; }
    }

    public async Task ConnectAsync(ConnectTarget target, ProxyCredentials creds, CancellationToken ct = default)
    {
        if (!File.Exists(_singBoxPath)) throw new FileNotFoundException("sing-box.exe not found next to the app.", _singBoxPath);
        if (Process.GetProcessesByName("Windscribe").Length > 0)
            throw new InvalidOperationException("The Windscribe desktop app is running. Quit it first (its firewall would block this tunnel).");

        await DisconnectAsync(keepWanting: true);
        _creds = creds;
        _wantConnected = true;
        SetStatus(TunnelStatus.Connecting, $"Connecting to {target.LocationName} – {target.DataCenterName}…");
        await StartProcessAsync(target, initial: true, ct);
        StartSupervisor();
    }

    /// <summary>A sing-box left running by an earlier session (e.g. after signing out elsewhere or a crash).</summary>
    public bool HasOrphanedEngine()
    {
        var st = LoadState();
        if (st == null) return false;
        try { return Process.GetProcessById(st.Pid).ProcessName.Equals("sing-box", StringComparison.OrdinalIgnoreCase); }
        catch (ArgumentException) { DeleteState(); return false; }
    }

    public async Task StopOrphanedEngineAsync()
    {
        var st = LoadState();
        if (st != null)
            try { var p = Process.GetProcessById(st.Pid); _proc = p; } catch (ArgumentException) { }
        await DisconnectAsync();
    }

    public async Task DisconnectAsync(bool keepWanting = false)
    {
        _wantConnected = keepWanting;
        _supervisor?.Cancel();
        _supervisor = null;
        Process? p;
        lock (_gate) { p = _proc; _proc = null; }
        if (p != null)
        {
            SetStatus(TunnelStatus.Disconnecting, null);
            try { if (!p.HasExited) { p.Kill(); await p.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); } }
            catch { /* already gone */ }
        }
        // Belt and braces: no stray engine may keep routes in place.
        foreach (var stray in Process.GetProcessesByName("sing-box"))
            try
            {
                if (stray.MainModule?.FileName?.Equals(_singBoxPath, StringComparison.OrdinalIgnoreCase) == true) stray.Kill();
            }
            catch { /* not ours or not accessible */ }
        // The tunnel answers lookups with stand-in (fake) addresses; don't let Windows keep them.
        if (p != null) StaleConnections.FlushDnsCache();
        DeleteState();
        _state = null;
        ResolvedHosts = Array.Empty<string>();
        LastHealthCheckUtc = null; LastHealthOk = null;
        if (!keepWanting) SetStatus(TunnelStatus.Disconnected, "Disconnected. Normal internet restored.");
    }

    async Task StartProcessAsync(ConnectTarget target, bool initial, CancellationToken ct)
    {
        Directory.CreateDirectory(_runDir);
        // Resolve the proxy hostnames now, with normal DNS (the tunnel isn't up yet).
        var resolved = new List<ResolvedHost>();
        foreach (var h in target.Hostnames)
        {
            try
            {
                var ips = await Dns.GetHostAddressesAsync(h, AddressFamily.InterNetwork, ct);
                if (ips.Length > 0) resolved.Add(new ResolvedHost(h, ips[0].ToString()));
            }
            catch (SocketException ex) { Log?.Invoke($"DNS failed for {h}: {ex.Message}"); }
        }
        if (resolved.Count == 0) throw new InvalidOperationException("Could not resolve any server for this location.");
        ResolvedHosts = resolved.Select(r => $"{r.Hostname} -> {r.Address}").ToList();
        Log?.Invoke("Servers: " + string.Join(", ", ResolvedHosts));

        var clashPort = FreePort();
        var probePort = FreePort();
        var secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        var cfgPath = Path.Combine(_runDir, "config.json");
        File.WriteAllText(cfgPath, SingBoxConfig.Build(new SingBoxOptions
        {
            Hosts = resolved,
            Credentials = _creds!,
            Mode = TunnelMode.FullTun,
            ClashApiPort = clashPort,
            ClashApiSecret = secret,
            ProbePort = probePort,
            LogPath = LogPath,
            AppProcessName = Path.GetFileName(Environment.ProcessPath) ?? "Access.exe",
            // Windscribe's own hosts must resolve to real addresses (pings, reconnects), not fake ones.
            RealDnsDomains = KnownProxyHosts.Concat(target.Hostnames).Select(SingBoxConfig.ParentDomain)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
        }));
        try
        {
            try { File.Delete(LogPath); } catch { }
            var psi = new ProcessStartInfo(_singBoxPath, $"run -c \"{cfgPath}\" -D \"{_runDir}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = _runDir,
            };
            var p = Process.Start(psi) ?? throw new InvalidOperationException("sing-box failed to start.");
            lock (_gate) _proc = p;
            _state = new RunState(p.Id, DateTime.UtcNow, clashPort, secret, probePort, target);
            SaveState(_state);

            // Wait for the API to come up (or the process to die).
            var deadline = DateTime.UtcNow.AddSeconds(15);
            var apiUp = false;
            while (DateTime.UtcNow < deadline && !apiUp)
            {
                if (p.HasExited)
                    throw new InvalidOperationException("sing-box exited: " + TailLog(15));
                apiUp = await ClashGetAsync("/version", ct) != null;
                if (!apiUp) await Task.Delay(250, ct);
            }
            if (!apiUp) throw new InvalidOperationException("sing-box didn't start in time: " + TailLog(15));
        }
        finally
        {
            // The config holds the proxy password; sing-box has read it, so don't leave it on disk.
            try { File.Delete(cfgPath); } catch { }
        }

        await ResetConnectionsOutsideTunnelAsync(_state.Pid, ct);

        // The adapter is up (traffic is now blocked or tunnelled). Only claim "Connected" once a
        // request has actually made it through the Windscribe server.
        var healthy = await UpstreamHealthyAsync(ct) || await UpstreamHealthyAsync(ct);
        if (healthy)
            SetStatus(TunnelStatus.Connected, $"Connected: {target.LocationName} – {target.DataCenterName}");
        else if (initial)
            throw new InvalidOperationException("The Windscribe server didn't let traffic through (wrong proxy credentials, or server down). " + TailLog(8));
        else
            SetStatus(TunnelStatus.Reconnecting, "Engine restarted, but the Windscribe server isn't answering yet — internet blocked until it does.");
    }

    /// <summary>
    /// Connections opened before the tunnel (or while the engine was down) stay on Wi-Fi/Ethernet for
    /// as long as they live. Reset them so their apps reconnect through the tunnel.
    /// </summary>
    async Task ResetConnectionsOutsideTunnelAsync(int enginePid, CancellationToken ct)
    {
        try
        {
            var tun = IPAddress.Parse(SingBoxConfig.TunAddressV4);
            if (!await StaleConnections.WaitForTunnelRouteAsync(tun, TimeSpan.FromSeconds(5), ct))
                Log?.Invoke("The tunnel's route didn't show up within 5 s; resetting old connections anyway.");
            // Keep sing-box's own connections to the Windscribe servers, and ours (routed direct by design).
            var keep = new HashSet<int> { enginePid, Environment.ProcessId };
            var (reset, failed) = StaleConnections.ResetOutsideTunnel(tun, keep);
            if (reset > 0 || failed > 0)
                Log?.Invoke($"Reset {reset} connection(s) opened outside the tunnel so they reconnect through it"
                    + (failed > 0 ? $"; {failed} couldn't be reset." : "."));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log?.Invoke("Couldn't reset connections opened before the tunnel: " + ex.Message);
        }
    }

    // ---------------- supervision ----------------

    void StartSupervisor()
    {
        _supervisor?.Cancel();
        var cts = _supervisor = new CancellationTokenSource();
        _ = Task.Run(() => SuperviseAsync(cts.Token));
    }

    async Task SuperviseAsync(CancellationToken ct)
    {
        int tick = 0, failures = 0, restartDelay = 1;
        bool lastEdge = false;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(1000, ct);
                tick++;
                Process? p; lock (_gate) p = _proc;

                if (p == null || p.HasExited)
                {
                    if (!_wantConnected || _state == null) return;
                    // Engine died: the adapter is gone, so traffic is DIRECT until we restart it.
                    if (Status != TunnelStatus.NotProtected)
                    {
                        Log?.Invoke("WARNING: sing-box stopped unexpectedly — NOT PROTECTED until it restarts. " + TailLog(5));
                        SetStatus(TunnelStatus.NotProtected, "NOT PROTECTED: the tunnel engine stopped and traffic is using your real connection. Restarting…");
                    }
                    try { EngineRestarts++; await StartProcessAsync(_state.Target, initial: false, ct); restartDelay = 1; }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        LastError = "Engine restart failed: " + ex.Message;
                        Log?.Invoke($"Restart failed ({ex.Message}); retrying in {restartDelay}s.");
                        await Task.Delay(TimeSpan.FromSeconds(restartDelay), ct);
                        restartDelay = Math.Min(restartDelay * 2, 30);
                    }
                    continue;
                }

                var conns = await ClashGetAsync("/connections", ct);
                if (conns != null)
                {
                    var up = conns["uploadTotal"]?.GetValue<long>() ?? 0;
                    var down = conns["downloadTotal"]?.GetValue<long>() ?? 0;
                    var now = DateTime.UtcNow;
                    var secs = Math.Max(0.5, (now - _lastSampleUtc).TotalSeconds);
                    if (_lastSampleUtc != default && up >= _lastUp && down >= _lastDown)
                        Traffic?.Invoke(new TrafficSample(up, down, (long)((up - _lastUp) / secs), (long)((down - _lastDown) / secs)));
                    _lastUp = up; _lastDown = down; _lastSampleUtc = now;

                    var edge = DetectEdgeDoubleProxy(conns);
                    if (edge != lastEdge) { lastEdge = edge; EdgeDoubleProxy?.Invoke(edge); }
                }

                // Every 15 s: is the upstream actually usable? (urltest already fails over between hosts.)
                if (tick % 15 == 0)
                {
                    var ok = await UpstreamHealthyAsync(ct);
                    if (ok)
                    {
                        if (Status != TunnelStatus.Connected) SetStatus(TunnelStatus.Connected, "Connection restored.");
                        failures = 0;
                    }
                    else if (++failures >= 2 && Status == TunnelStatus.Connected)
                        SetStatus(TunnelStatus.Reconnecting, "Windscribe server not responding — internet blocked until it recovers (kill switch).");
                }
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex) { Log?.Invoke("Supervisor: " + ex.Message); }
        }
    }

    bool DetectEdgeDoubleProxy(JsonNode conns)
    {
        if (conns["connections"] is not JsonArray arr) return false;
        foreach (var c in arr)
        {
            var md = c?["metadata"];
            var proc = md?["process"]?.ToString() ?? Path.GetFileName(md?["processPath"]?.ToString() ?? "");
            if (!proc.Equals("msedge.exe", StringComparison.OrdinalIgnoreCase)) continue;
            var host = md?["host"]?.ToString() ?? "";
            if (host.Length > 0 && (KnownProxyHosts.Contains(host) || host.EndsWith(".totallyacdn.com", StringComparison.OrdinalIgnoreCase)
                && !host.StartsWith("api.") && !host.StartsWith("assets.")))
                return true;
        }
        return false;
    }

    /// <summary>True if a real request gets through the Windscribe proxy (via the local probe port).</summary>
    async Task<bool> UpstreamHealthyAsync(CancellationToken ct)
    {
        var st = _state;
        if (st == null) return false;
        using var h = new HttpClient(new SocketsHttpHandler
        {
            Proxy = new WebProxy($"http://127.0.0.1:{st.ProbePort}"),
            UseProxy = true,
        }) { Timeout = TimeSpan.FromSeconds(8) };
        bool ok;
        try
        {
            using var resp = await h.GetAsync("http://www.gstatic.com/generate_204", ct);
            ok = resp.StatusCode == HttpStatusCode.NoContent;
        }
        catch when (!ct.IsCancellationRequested) { ok = false; }
        LastHealthCheckUtc = DateTime.UtcNow;
        LastHealthOk = ok;
        return ok;
    }

    // ---------------- info ----------------

    /// <summary>Asks ipinfo.io through the tunnel's local probe port what the world sees.</summary>
    public async Task<ExitInfo?> GetExitInfoAsync(CancellationToken ct = default)
    {
        if (_state == null) return null;
        using var h = new HttpClient(new SocketsHttpHandler
        {
            Proxy = new WebProxy($"http://127.0.0.1:{_state.ProbePort}"),
            UseProxy = true,
        }) { Timeout = TimeSpan.FromSeconds(12) };
        try
        {
            var j = JsonNode.Parse(await h.GetStringAsync("https://ipinfo.io/json", ct));
            return new ExitInfo(j?["ip"]?.ToString() ?? "?", j?["city"]?.ToString(), j?["region"]?.ToString(), j?["country"]?.ToString());
        }
        catch { return null; }
    }

    public string TailLog(int lines)
    {
        try
        {
            using var fs = new FileStream(LogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var sr = new StreamReader(fs);
            var all = sr.ReadToEnd().Split('\n');
            var tail = string.Join("\n", all.TakeLast(lines + 1)).Trim();
            return Redact(tail);
        }
        catch { return ""; }
    }

    /// <summary>Removes the proxy password, proxy username and local API secret from text meant for the user.</summary>
    public string Redact(string text)
    {
        foreach (var secret in new[] { _creds?.Password, _creds?.Username, _state?.ClashSecret })
            if (!string.IsNullOrEmpty(secret) && secret.Length >= 4) text = text.Replace(secret, "***");
        return text;
    }

    // ---------------- helpers ----------------

    async Task<JsonNode?> ClashGetAsync(string path, CancellationToken ct, TimeSpan? timeout = null)
    {
        var st = _state;
        if (st == null) return null;
        using var req = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{st.ClashPort}{path}");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", st.ClashSecret);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout ?? TimeSpan.FromSeconds(3));
        try
        {
            using var resp = await _local.SendAsync(req, cts.Token);
            if (!resp.IsSuccessStatusCode) return null;
            return JsonNode.Parse(await resp.Content.ReadAsStringAsync(cts.Token));
        }
        catch when (!ct.IsCancellationRequested) { return null; }
    }

    void SetStatus(TunnelStatus s, string? message)
    {
        Status = s;
        if (s is TunnelStatus.Reconnecting or TunnelStatus.NotProtected && message != null) LastError = message;
        if (message != null) Log?.Invoke(message);
        StatusChanged?.Invoke(s, message);
    }

    static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    RunState? LoadState()
    {
        try { return File.Exists(_statePath) ? JsonSerializer.Deserialize<RunState>(File.ReadAllText(_statePath)) : null; }
        catch { return null; }
    }
    void SaveState(RunState s) => File.WriteAllText(_statePath, JsonSerializer.Serialize(s));
    void DeleteState() { try { File.Delete(_statePath); } catch { } }

    public void Dispose()
    {
        // Intentionally does NOT stop sing-box: closing the window must not drop the kill switch.
        _supervisor?.Cancel();
        _local.Dispose();
    }
}
