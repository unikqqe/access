using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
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
    /// <summary>Moving to another server. The tunnel stays up; traffic uses the old server until the new one answers.</summary>
    Switching,
}

public sealed record TrafficSample(long UploadTotal, long DownloadTotal, long UploadPerSec, long DownloadPerSec);

public sealed record ExitInfo(string Ip, string? City, string? Region, string? Country);

/// <summary>What is needed to (re)start the tunnel for one data center.</summary>
public sealed record ConnectTarget(string LocationName, string CountryCode, int DataCenterId, string DataCenterName, IReadOnlyList<string> Hostnames);

/// <summary>Persisted while connected so a relaunched UI can find and adopt the running engines.</summary>
/// <remarks>The positional fields describe the front engine. The rest is null in a file written by Access 1.1,
/// where one engine did everything; such a tunnel is adopted as it is but can't switch servers.</remarks>
public sealed record RunState(int Pid, DateTime StartedUtc, int ClashPort, string ClashSecret, int ProbePort, ConnectTarget Target)
{
    public int[]? SlotPorts { get; init; }
    public string? SlotPassword { get; init; }
    public int ActiveSlot { get; init; }
    public int? UpstreamPid { get; init; }
    public int? UpstreamApiPort { get; init; }
    public DateTime? UpstreamStartedUtc { get; init; }
    /// <summary>The target's hosts as resolved when its upstream was started, so a crashed upstream restarts without DNS.</summary>
    public ResolvedHost[]? Hosts { get; init; }
    [JsonIgnore] public bool IsSplit => SlotPorts is { Length: 2 } && !string.IsNullOrEmpty(SlotPassword);
}

/// <summary>
/// Owns the sing-box processes. They are started detached (not tied to the UI's lifetime) so that if the
/// UI crashes the tunnel — and therefore the kill switch — stays in place.
/// <para>Two engines make up the tunnel (see <see cref="SingBoxOptions"/>): a long-lived <b>front</b> that owns
/// the adapter, and an <b>upstream</b> per server behind one of two local slots. Changing servers swaps the
/// upstream while the front keeps the adapter, routes and DNS in place, so no traffic can escape the tunnel.</para>
/// </summary>
public sealed class TunnelController : IDisposable
{
    const string SlotUsername = "access";

    readonly string _singBoxPath;
    readonly string _runDir = Path.Combine(AppPaths.DataDir, "run");
    readonly string _statePath;
    readonly HttpClient _local = new(new SocketsHttpHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(4) };
    readonly object _gate = new();
    /// <summary>Held while engines are started, swapped or stopped, so connect, switch, supervisor and disconnect never overlap.</summary>
    readonly SemaphoreSlim _ops = new(1, 1);

    Process? _proc;        // front engine (owns the adapter)
    Process? _upstream;    // upstream engine behind the active slot
    Process? _pending;     // upstream being brought up by a switch, not yet carrying traffic
    RunState? _state;
    ProxyCredentials? _creds;
    CancellationTokenSource? _supervisor;
    CancellationTokenSource? _switchCts;
    long _lastUp, _lastDown, _baseUp, _baseDown;
    DateTime _lastSampleUtc;
    bool _wantConnected;

    public TunnelStatus Status { get; private set; } = TunnelStatus.Disconnected;
    public ConnectTarget? CurrentTarget => _state?.Target;
    public string LogPath => Path.Combine(_runDir, "sing-box.log");
    string UpstreamLog(int slot) => Path.Combine(_runDir, $"sing-box-server-{(char)('a' + slot)}.log");
    /// <summary>Log of the upstream engine carrying traffic now, if the tunnel has one.</summary>
    public string? UpstreamLogPath => _state is { IsSplit: true } st ? UpstreamLog(st.ActiveSlot) : null;
    public IReadOnlySet<string> KnownProxyHosts { get; set; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    // ---- read-only diagnostics (never expose secrets through these) ----
    public string EnginePath => _singBoxPath;
    public string RunDirectory => _runDir;
    public int? EnginePid => _state?.Pid;
    public DateTime? EngineStartedUtc => _state?.StartedUtc;
    public int? ProbePort => _state?.ProbePort;
    public int? ApiPort => _state?.ClashPort;
    public int? UpstreamPid => _state?.UpstreamPid;
    public DateTime? UpstreamStartedUtc => _state?.UpstreamStartedUtc;
    public int? UpstreamPort => _state is { IsSplit: true } st ? st.SlotPorts![st.ActiveSlot] : null;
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

    /// <summary>If engines from a previous UI session are still running, adopt them.</summary>
    public bool TryReattach(ProxyCredentials creds)
    {
        var st = LoadState();
        if (st == null) return false;
        var p = OurEngine(st.Pid);
        if (p == null) { DeleteState(); return false; }
        _proc = p; _state = st; _creds = creds; _wantConnected = true;
        // A missing upstream is restarted by the supervisor (traffic is blocked meanwhile, not leaked).
        if (st.IsSplit && st.UpstreamPid is int up) _upstream = OurEngine(up);
        ResolvedHosts = st.Hosts is { Length: > 0 } h ? Describe(h) : st.Target.Hostnames;
        SetStatus(TunnelStatus.Connected, st.IsSplit
            ? "Reattached to the running tunnel."
            : "Reattached to a tunnel started by an older Access. Disconnect and connect once before changing servers.");
        StartSupervisor();
        return true;
    }

    public async Task ConnectAsync(ConnectTarget target, ProxyCredentials creds, CancellationToken ct = default)
    {
        if (!File.Exists(_singBoxPath)) throw new FileNotFoundException("sing-box.exe not found next to the app.", _singBoxPath);
        if (Process.GetProcessesByName("Windscribe").Length > 0)
            throw new InvalidOperationException("The Windscribe desktop app is running. Quit it first (its firewall would block this tunnel).");

        await DisconnectAsync(keepWanting: true);
        await _ops.WaitAsync(ct);
        try
        {
            _creds = creds;
            _wantConnected = true;
            ResetTraffic();
            SetStatus(TunnelStatus.Connecting, $"Connecting to {Describe(target)}…");

            // 1. The server engine on its own local port, checked before any traffic is redirected.
            //    The proxy names resolve with normal DNS: the tunnel isn't up yet.
            var hosts = await ResolveAsync(target, ct);
            var slotPorts = new[] { FreePort(), FreePort() };
            var slotPassword = NewSecret();
            var secret = NewSecret();
            var up = await StartUpstreamAsync(hosts, creds, 0, slotPorts[0], slotPassword, secret, p => { lock (_gate) _upstream = p; }, ct);
            ResolvedHosts = Describe(hosts);
            if (!await SlotHealthyAsync(slotPorts[0], slotPassword, ct) && !await SlotHealthyAsync(slotPorts[0], slotPassword, ct))
                throw new InvalidOperationException("The Windscribe server didn't let traffic through (wrong proxy credentials, or server down). " + TailLog(UpstreamLog(0), 8));

            // 2. The tunnel itself, sending everything to that slot.
            _state = new RunState(0, default, 0, secret, 0, target)
            {
                SlotPorts = slotPorts, SlotPassword = slotPassword, ActiveSlot = 0,
                UpstreamPid = up.Proc.Id, UpstreamApiPort = up.ApiPort, UpstreamStartedUtc = up.StartedUtc, Hosts = hosts.ToArray(),
            };
            await StartFrontAsync(ct);

            // Only claim "Connected" once a request has made it through the tunnel and the Windscribe server.
            if (!await UpstreamHealthyAsync(ct) && !await UpstreamHealthyAsync(ct))
                throw new InvalidOperationException("The tunnel started, but traffic didn't get through it to the Windscribe server. " + TailLog(LogPath, 8));
            SetStatus(TunnelStatus.Connected, $"Connected: {Describe(target)}");
        }
        finally { _ops.Release(); }
        StartSupervisor();
    }

    /// <summary>
    /// Moves the tunnel to another server without taking it down. The new server is started next to the
    /// current one and checked on its own; only then is traffic moved over, and the old server stopped.
    /// The adapter, routes and DNS stay in place throughout, so nothing goes out directly. If the new
    /// server doesn't answer, the tunnel stays on the current one and this throws.
    /// </summary>
    public async Task SwitchAsync(ConnectTarget target, ProxyCredentials creds, CancellationToken ct = default)
    {
        if (_state is not { } current || !_wantConnected) throw new InvalidOperationException("Not connected.");
        if (!current.IsSplit)
            throw new InvalidOperationException("This tunnel was started by an older version of Access, which can't change servers while connected. Disconnect and connect once; after that, switching keeps the tunnel up.");

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _switchCts = cts;
        try { await _ops.WaitAsync(cts.Token); }
        catch { _switchCts = null; throw; }
        var before = Status;
        Process? fresh = null;
        var selected = false;
        try
        {
            var st = _state ?? throw new InvalidOperationException("Not connected.");
            Process? front; lock (_gate) front = _proc;
            if (front == null || front.HasExited) throw new InvalidOperationException("The tunnel engine is restarting. Try again in a moment.");
            var from = Describe(st.Target);
            SetStatus(TunnelStatus.Switching, $"Switching to {Describe(target)}… Your traffic stays on {from} until it answers.");

            // Looked up through the tunnel; the front answers Windscribe's names from the network's resolver.
            var hosts = await ResolveAsync(target, cts.Token);
            var slot = 1 - st.ActiveSlot;
            var port = st.SlotPorts![slot];
            var up = await StartUpstreamAsync(hosts, creds, slot, port, st.SlotPassword!, st.ClashSecret, p => { lock (_gate) _pending = p; }, cts.Token);
            fresh = up.Proc;
            if (!await SlotHealthyAsync(port, st.SlotPassword!, cts.Token) && !await SlotHealthyAsync(port, st.SlotPassword!, cts.Token))
                throw new InvalidOperationException($"{Describe(target)} didn't let traffic through, so Access stayed on {from}. " + TailLog(UpstreamLog(slot), 6));

            // Move traffic over. Connections still on the old server are closed and their apps reconnect.
            selected = true;
            if (!await SelectSlotAsync(st.ClashPort, st.ClashSecret, slot, cts.Token))
                throw new InvalidOperationException($"The tunnel engine didn't take the new server, so Access stayed on {from}.");

            // Committed: from here on the new server carries everything. Don't let a late cancel undo it.
            Process? old;
            lock (_gate) { old = _upstream; _upstream = fresh; _pending = null; }
            fresh = null;
            _creds = creds;
            _state = st with
            {
                Target = target, ActiveSlot = slot, Hosts = hosts.ToArray(),
                UpstreamPid = up.Proc.Id, UpstreamApiPort = up.ApiPort, UpstreamStartedUtc = up.StartedUtc,
            };
            SaveState(_state);
            ResolvedHosts = Describe(hosts);
            NewTrafficEpoch();
            await StopAsync(old);
            SetStatus(TunnelStatus.Connected, $"Switched to {Describe(target)}. The tunnel stayed up throughout.");
        }
        catch
        {
            if (fresh != null)
            {
                // The old server keeps (or goes back to) carrying traffic; the new one is dropped.
                if (selected && _wantConnected && _state is { } st)
                    await SelectSlotAsync(st.ClashPort, st.ClashSecret, st.ActiveSlot, CancellationToken.None);
                lock (_gate) if (_pending == fresh) _pending = null;
                await StopAsync(fresh);
            }
            if (_wantConnected && Status == TunnelStatus.Switching)
                SetStatus(before is TunnelStatus.Switching ? TunnelStatus.Connected : before, null);
            throw;
        }
        finally
        {
            _switchCts = null;
            _ops.Release();
        }
    }

    /// <summary>A sing-box left running by an earlier session (e.g. after signing out elsewhere or a crash).</summary>
    public bool HasOrphanedEngine()
    {
        var st = LoadState();
        if (st == null) return false;
        if (OurEngine(st.Pid) != null) return true;
        DeleteState();
        return false;
    }

    public async Task StopOrphanedEngineAsync()
    {
        var st = LoadState();
        if (st != null)
            lock (_gate) { _proc = OurEngine(st.Pid); _upstream = st.UpstreamPid is int u ? OurEngine(u) : null; }
        await DisconnectAsync();
    }

    public async Task DisconnectAsync(bool keepWanting = false)
    {
        _wantConnected = keepWanting;
        _supervisor?.Cancel();
        _supervisor = null;
        try { _switchCts?.Cancel(); } catch (ObjectDisposedException) { }
        await _ops.WaitAsync();
        try
        {
            Process? front, up, pending;
            lock (_gate) { front = _proc; up = _upstream; pending = _pending; _proc = _upstream = _pending = null; }
            if (front != null || up != null || pending != null) SetStatus(TunnelStatus.Disconnecting, null);
            // The front owns the adapter: stop it first, so nothing stays routed into a slot that is going away.
            await StopAsync(front);
            await StopAsync(up);
            await StopAsync(pending);
            // Belt and braces: no stray engine may keep routes in place.
            foreach (var stray in Process.GetProcessesByName("sing-box"))
                try
                {
                    if (stray.MainModule?.FileName?.Equals(_singBoxPath, StringComparison.OrdinalIgnoreCase) == true) stray.Kill();
                }
                catch { /* not ours or not accessible */ }
            // The tunnel answers lookups with stand-in (fake) addresses; don't let Windows keep them.
            if (front != null) StaleConnections.FlushDnsCache();
            DeleteState();
            _state = null;
            ResolvedHosts = Array.Empty<string>();
            LastHealthCheckUtc = null; LastHealthOk = null;
            if (!keepWanting) SetStatus(TunnelStatus.Disconnected, "Disconnected. Normal internet restored.");
        }
        finally { _ops.Release(); }
    }

    // ---------------- engines ----------------

    sealed record StartedEngine(Process Proc, int ApiPort, DateTime StartedUtc);

    /// <summary>
    /// Resolves the data center's proxy hosts, all at once (normal DNS before the tunnel is up, the front's DNS
    /// after). A host that can't be looked up falls back to the address it last had (from pings or a connect).
    /// </summary>
    async Task<List<ResolvedHost>> ResolveAsync(ConnectTarget target, CancellationToken ct)
    {
        var lookups = await Task.WhenAll(target.Hostnames.Select(async h =>
        {
            try
            {
                using var dnsCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                dnsCts.CancelAfter(TimeSpan.FromSeconds(8));
                var ips = await Dns.GetHostAddressesAsync(h, AddressFamily.InterNetwork, dnsCts.Token);
                if (ips.Length > 0)
                {
                    KnownAddresses.Remember(h, ips[0].ToString());
                    return new ResolvedHost(h, ips[0].ToString());
                }
            }
            catch (Exception ex) when (ex is SocketException || ex is OperationCanceledException && !ct.IsCancellationRequested)
            {
                if (KnownAddresses.Get(h) is { } known)
                {
                    Log?.Invoke($"DNS failed for {h} ({ex.Message}); using its last known address.");
                    return new ResolvedHost(h, known);
                }
                Log?.Invoke($"DNS failed for {h}: {ex.Message}");
            }
            return null;
        }));
        ct.ThrowIfCancellationRequested();
        var resolved = lookups.OfType<ResolvedHost>().ToList();
        if (resolved.Count == 0) throw new InvalidOperationException($"Could not look up any server for {Describe(target)}.");
        Log?.Invoke("Servers: " + string.Join(", ", Describe(resolved)));
        return resolved;
    }

    /// <summary>Starts an upstream engine for one data center, listening on a slot's port.</summary>
    async Task<StartedEngine> StartUpstreamAsync(List<ResolvedHost> hosts, ProxyCredentials creds, int slot, int port, string slotPassword,
        string secret, Action<Process> onStarted, CancellationToken ct)
    {
        var apiPort = FreePort();
        var json = SingBoxConfig.Build(new SingBoxOptions
        {
            Hosts = hosts,
            Credentials = creds,
            ListenPort = port,
            ListenUsername = SlotUsername,
            ListenPassword = slotPassword,
            ClashApiPort = apiPort,
            ClashApiSecret = secret,
            LogPath = UpstreamLog(slot),
        });
        var p = await StartEngineAsync($"server-{(char)('a' + slot)}", json, UpstreamLog(slot), apiPort, secret, onStarted, ct);
        return new StartedEngine(p, apiPort, DateTime.UtcNow);
    }

    /// <summary>
    /// Starts the front engine from <see cref="_state"/> (its slots and active slot) and records it there.
    /// From the moment its adapter is up, all traffic is tunnelled or blocked.
    /// </summary>
    async Task StartFrontAsync(CancellationToken ct)
    {
        var st = _state!;
        var clashPort = FreePort();
        var probePort = FreePort();
        var json = SingBoxConfig.BuildFront(new FrontOptions
        {
            SlotPorts = st.SlotPorts!,
            SlotUsername = SlotUsername,
            SlotPassword = st.SlotPassword!,
            ActiveSlot = st.ActiveSlot,
            EnginePath = _singBoxPath,
            ProbePort = probePort,
            ClashApiPort = clashPort,
            ClashApiSecret = st.ClashSecret,
            LogPath = LogPath,
            AppProcessName = Path.GetFileName(Environment.ProcessPath) ?? "Access.exe",
            // Windscribe's own hosts must resolve to real addresses (pings, server changes), not fake ones.
            // The proxy servers' names come from the network's resolver; the rest of their domains (the API)
            // still resolves through the proxy.
            ProxyHosts = KnownProxyHosts.Concat(st.Target.Hostnames).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            RealDnsDomains = KnownProxyHosts.Concat(st.Target.Hostnames).Select(SingBoxConfig.ParentDomain)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            // Read now, while the tunnel adapter is down, so it is the network's own resolver.
            DirectDnsServer = NetworkDnsServer()?.ToString(),
        });
        var p = await StartEngineAsync("front", json, LogPath, clashPort, st.ClashSecret, x => { lock (_gate) _proc = x; }, ct);
        _state = st = st with { Pid = p.Id, StartedUtc = DateTime.UtcNow, ClashPort = clashPort, ProbePort = probePort };
        SaveState(st);
        // The engine's cache file remembers the last selection; make sure traffic uses the slot meant.
        if (!await SelectSlotAsync(clashPort, st.ClashSecret, st.ActiveSlot, ct))
            Log?.Invoke("Couldn't confirm the active server slot with the tunnel engine.");
        int? upPid; lock (_gate) upPid = _upstream?.Id;
        await ResetConnectionsOutsideTunnelAsync(new[] { p.Id, upPid ?? p.Id }, ct);
    }

    /// <summary>Writes the config, starts sing-box and waits for its API. The config holds secrets and is deleted once read.</summary>
    async Task<Process> StartEngineAsync(string name, string json, string logPath, int apiPort, string secret, Action<Process> onStarted, CancellationToken ct)
    {
        Directory.CreateDirectory(_runDir);
        var cfgPath = Path.Combine(_runDir, name + ".json");
        File.WriteAllText(cfgPath, json);
        Process? p = null;
        try
        {
            try { File.Delete(logPath); } catch { }
            var psi = new ProcessStartInfo(_singBoxPath, $"run -c \"{cfgPath}\" -D \"{_runDir}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = _runDir,
            };
            p = Process.Start(psi) ?? throw new InvalidOperationException("sing-box failed to start.");
            onStarted(p);

            // Wait for the API to come up (or the process to die).
            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (true)
            {
                if (p.HasExited) throw new InvalidOperationException("sing-box exited: " + TailLog(logPath, 15));
                if (await ClashGetAsync(apiPort, secret, "/version", ct) != null) return p;
                if (DateTime.UtcNow >= deadline) throw new InvalidOperationException("sing-box didn't start in time: " + TailLog(logPath, 15));
                await Task.Delay(250, ct);
            }
        }
        catch
        {
            await StopAsync(p);
            throw;
        }
        finally
        {
            // sing-box has read the config (or never will), so don't leave the proxy password on disk.
            try { File.Delete(cfgPath); } catch { }
        }
    }

    static async Task StopAsync(Process? p)
    {
        if (p == null) return;
        try { if (!p.HasExited) { p.Kill(); await p.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); } }
        catch { /* already gone */ }
    }

    /// <summary>Points the front's selector at a slot. Existing connections on the other slot are closed.</summary>
    async Task<bool> SelectSlotAsync(int clashPort, string secret, int slot, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Put, $"http://127.0.0.1:{clashPort}/proxies/{SingBoxConfig.ProxyTag}")
        {
            Content = new StringContent(JsonSerializer.Serialize(new { name = SingBoxConfig.SlotTags[slot] }), System.Text.Encoding.UTF8, "application/json"),
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret);
        try
        {
            using var resp = await _local.SendAsync(req, ct);
            return resp.IsSuccessStatusCode;
        }
        catch when (!ct.IsCancellationRequested) { return false; }
    }

    /// <summary>
    /// Connections opened before the tunnel (or while the engine was down) stay on Wi-Fi/Ethernet for
    /// as long as they live. Reset them so their apps reconnect through the tunnel.
    /// </summary>
    async Task ResetConnectionsOutsideTunnelAsync(IEnumerable<int> enginePids, CancellationToken ct)
    {
        try
        {
            var tun = IPAddress.Parse(SingBoxConfig.TunAddressV4);
            if (!await StaleConnections.WaitForTunnelRouteAsync(tun, TimeSpan.FromSeconds(5), ct))
                Log?.Invoke("The tunnel's route didn't show up within 5 s; resetting old connections anyway.");
            // Keep the engines' own connections to the Windscribe servers, and ours (routed direct by design).
            var keep = new HashSet<int>(enginePids) { Environment.ProcessId };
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

    /// <summary>
    /// The IPv4 DNS server of the network the PC is on (an adapter that is up and has a gateway, not the
    /// tunnel's). Read while the tunnel adapter is down.
    /// </summary>
    static IPAddress? NetworkDnsServer()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up
                            && n.NetworkInterfaceType is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                            && !n.Name.Equals("Access", StringComparison.OrdinalIgnoreCase)
                            && !n.Description.Contains("Wintun", StringComparison.OrdinalIgnoreCase))
                .Select(n => n.GetIPProperties())
                .Where(ip => ip.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any)))
                .SelectMany(ip => ip.DnsAddresses)
                .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a) && !a.Equals(IPAddress.Any));
        }
        catch { return null; }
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
                // A connect or server switch is under way: it owns the engines and the status.
                if (_ops.CurrentCount == 0) continue;
                Process? front, up; lock (_gate) { front = _proc; up = _upstream; }
                var frontDown = front == null || front.HasExited;

                if (frontDown || _state is { IsSplit: true } && (up == null || up.HasExited))
                {
                    if (!_wantConnected || _state == null) return;
                    if (!await _ops.WaitAsync(0, ct)) continue;
                    bool recovered;
                    try { recovered = await RecoverAsync(frontDown, ct); }
                    finally { _ops.Release(); }
                    if (recovered) restartDelay = 1;
                    else
                    {
                        Log?.Invoke($"Retrying in {restartDelay}s.");
                        await Task.Delay(TimeSpan.FromSeconds(restartDelay), ct);
                        restartDelay = Math.Min(restartDelay * 2, 30);
                    }
                    continue;
                }

                SampleTraffic(await ClashGetAsync("/connections", ct, upstream: true));
                var conns = await ClashGetAsync("/connections", ct);
                if (conns != null)
                {
                    var edge = DetectEdgeDoubleProxy(conns);
                    if (edge != lastEdge) { lastEdge = edge; EdgeDoubleProxy?.Invoke(edge); }
                }

                // Every 15 s: is the upstream actually usable? (urltest already fails over between hosts.)
                if (tick % 15 == 0)
                {
                    var checkedState = _state;
                    var ok = await UpstreamHealthyAsync(ct);
                    // A switch that started or finished meanwhile has made this result stale.
                    if (!ReferenceEquals(checkedState, _state) || _ops.CurrentCount == 0) continue;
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

    /// <summary>Restarts whichever engine stopped. Returns false if it couldn't (the caller backs off and retries).</summary>
    async Task<bool> RecoverAsync(bool frontDown, CancellationToken ct)
    {
        var st = _state!;
        try
        {
            if (frontDown)
            {
                // The adapter is gone, so traffic is DIRECT until the front is back. It needs nothing from the
                // network to start, so bring it up first; a live upstream keeps serving its slot.
                if (Status != TunnelStatus.NotProtected)
                {
                    Log?.Invoke("WARNING: the tunnel engine stopped unexpectedly — NOT PROTECTED until it restarts. " + TailLog(LogPath, 5));
                    SetStatus(TunnelStatus.NotProtected, "NOT PROTECTED: the tunnel engine stopped and traffic is using your real connection. Restarting…");
                }
                if (!st.IsSplit)
                    // Started by Access 1.1 as a single engine: move to the two-engine layout.
                    _state = st with { SlotPorts = new[] { FreePort(), FreePort() }, SlotPassword = NewSecret(), ActiveSlot = 0, UpstreamPid = null, UpstreamApiPort = null };
                EngineRestarts++;
                await StartFrontAsync(ct);
                SetStatus(TunnelStatus.Reconnecting, "Tunnel engine restarted. Internet is blocked until the Windscribe server answers.");
            }

            Process? up; lock (_gate) up = _upstream;
            if (up == null || up.HasExited)
            {
                // Traffic is blocked (the slot is dead), not leaked: the front is up.
                if (!frontDown && Status != TunnelStatus.Reconnecting)
                {
                    Log?.Invoke("The server engine stopped unexpectedly. " + TailLog(UpstreamLogPath ?? LogPath, 5));
                    SetStatus(TunnelStatus.Reconnecting, "The server engine stopped. Internet is blocked until it restarts (kill switch).");
                }
                st = _state!;
                // Same server as before: reuse the addresses it was started with, so a restart needs no DNS.
                var hosts = st.Hosts is { Length: > 0 } known ? known.ToList() : await ResolveAsync(st.Target, ct);
                if (!frontDown) EngineRestarts++;
                var started = await StartUpstreamAsync(hosts, _creds!, st.ActiveSlot, st.SlotPorts![st.ActiveSlot], st.SlotPassword!, st.ClashSecret,
                    p => { lock (_gate) _upstream = p; }, ct);
                _state = st with { UpstreamPid = started.Proc.Id, UpstreamApiPort = started.ApiPort, UpstreamStartedUtc = started.StartedUtc, Hosts = hosts.ToArray() };
                SaveState(_state);
                ResolvedHosts = Describe(hosts);
                NewTrafficEpoch();
            }

            if (await UpstreamHealthyAsync(ct) || await UpstreamHealthyAsync(ct))
                SetStatus(TunnelStatus.Connected, $"Connected: {Describe(_state!.Target)}");
            else if (Status != TunnelStatus.Reconnecting)
                SetStatus(TunnelStatus.Reconnecting, "Engine restarted, but the Windscribe server isn't answering yet — internet blocked until it does.");
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LastError = "Engine restart failed: " + ex.Message;
            Log?.Invoke($"Restart failed ({ex.Message}).");
            return false;
        }
    }

    void ResetTraffic()
    {
        _lastUp = _lastDown = _baseUp = _baseDown = 0;
        _lastSampleUtc = default;
    }

    /// <summary>A new upstream engine counts from zero; keep the totals running across it.</summary>
    void NewTrafficEpoch()
    {
        _baseUp = _lastUp;
        _baseDown = _lastDown;
    }

    /// <summary>
    /// Traffic is counted by the upstream engine: everything it carries went through Windscribe. (The front
    /// also sees the upstream's own connections to the servers, so its counters would count it all twice.)
    /// </summary>
    void SampleTraffic(JsonNode? conns)
    {
        if (conns == null) return;
        var up = _baseUp + (conns["uploadTotal"]?.GetValue<long>() ?? 0);
        var down = _baseDown + (conns["downloadTotal"]?.GetValue<long>() ?? 0);
        var now = DateTime.UtcNow;
        var secs = Math.Max(0.5, (now - _lastSampleUtc).TotalSeconds);
        if (_lastSampleUtc != default && up >= _lastUp && down >= _lastDown)
            Traffic?.Invoke(new TrafficSample(up, down, (long)((up - _lastUp) / secs), (long)((down - _lastDown) / secs)));
        _lastUp = up; _lastDown = down; _lastSampleUtc = now;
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

    /// <summary>True if a real request gets through the tunnel and the Windscribe proxy (via the front's probe port).</summary>
    async Task<bool> UpstreamHealthyAsync(CancellationToken ct)
    {
        var st = _state;
        if (st == null) return false;
        var ok = await ProbeAsync(new WebProxy($"http://127.0.0.1:{st.ProbePort}"), ct);
        LastHealthCheckUtc = DateTime.UtcNow;
        LastHealthOk = ok;
        return ok;
    }

    /// <summary>True if a request gets through one upstream engine on its own (its slot port), before traffic is sent there.</summary>
    /// <remarks>SOCKS5, as the front uses: over HTTP, sing-box answers the credential-less first try with a 407 and
    /// closes the connection, and .NET's retry with credentials then fails.</remarks>
    Task<bool> SlotHealthyAsync(int port, string password, CancellationToken ct) =>
        ProbeAsync(new WebProxy($"socks5://127.0.0.1:{port}") { Credentials = new NetworkCredential(SlotUsername, password) }, ct);

    static async Task<bool> ProbeAsync(WebProxy proxy, CancellationToken ct)
    {
        using var h = new HttpClient(new SocketsHttpHandler { Proxy = proxy, UseProxy = true }) { Timeout = TimeSpan.FromSeconds(8) };
        try
        {
            using var resp = await h.GetAsync("http://www.gstatic.com/generate_204", ct);
            return resp.StatusCode == HttpStatusCode.NoContent;
        }
        catch when (!ct.IsCancellationRequested) { return false; }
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

    /// <summary>The last lines of the tunnel (front) engine's log.</summary>
    public string TailLog(int lines) => TailLog(LogPath, lines);

    /// <summary>The last lines of the log of the server engine carrying traffic now.</summary>
    public string TailUpstreamLog(int lines) => UpstreamLogPath is { } p ? TailLog(p, lines) : "";

    string TailLog(string path, int lines)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var sr = new StreamReader(fs);
            var all = sr.ReadToEnd().Split('\n');
            var tail = string.Join("\n", all.TakeLast(lines + 1)).Trim();
            return Redact(tail);
        }
        catch { return ""; }
    }

    /// <summary>Removes the proxy password, proxy username and local secrets from text meant for the user.</summary>
    public string Redact(string text)
    {
        foreach (var secret in new[] { _creds?.Password, _creds?.Username, _state?.ClashSecret, _state?.SlotPassword })
            if (!string.IsNullOrEmpty(secret) && secret.Length >= 4) text = text.Replace(secret, "***");
        return text;
    }

    // ---------------- helpers ----------------

    static string Describe(ConnectTarget t) => $"{t.LocationName} – {t.DataCenterName}";
    static List<string> Describe(IEnumerable<ResolvedHost> hosts) => hosts.Select(r => $"{r.Hostname} -> {r.Address}").ToList();
    static string NewSecret() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16));

    /// <summary>The process, if it is still running and is a sing-box.</summary>
    static Process? OurEngine(int pid)
    {
        try
        {
            var p = Process.GetProcessById(pid);
            return p.ProcessName.Equals("sing-box", StringComparison.OrdinalIgnoreCase) && !p.HasExited ? p : null;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { return null; }
    }

    /// <summary>GET on the front engine's API, or on the current upstream's (falls back to the front for a 1.1 tunnel).</summary>
    Task<JsonNode?> ClashGetAsync(string path, CancellationToken ct, bool upstream = false)
    {
        var st = _state;
        if (st == null) return Task.FromResult<JsonNode?>(null);
        var port = upstream && st.UpstreamApiPort is int u ? u : st.ClashPort;
        return ClashGetAsync(port, st.ClashSecret, path, ct);
    }

    async Task<JsonNode?> ClashGetAsync(int port, string secret, string path, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{port}{path}");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(3));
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
