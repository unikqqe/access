using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Data;
using Access.Core.Storage;
using Access.Core.Tunnel;
using Access.Core.Windscribe;
using Access.Diagnostics;

namespace Access.ViewModels;

public sealed class MainViewModel : Observable, IDisposable
{
    readonly WindscribeApi _api = new(domainCachePath: Path.Combine(AppPaths.DataDir, "api-domain.txt"));
    readonly SecretStore _secrets = new();
    readonly TunnelController _tunnel;
    static readonly string SettingsPath = Path.Combine(AppPaths.DataDir, "settings.json");

    StoredSecrets? _stored;
    SessionInfo? _session;
    // Held in memory only while a captcha is being solved; never written anywhere.
    (string User, string Pass, string? Token)? _pendingLogin;

    // ---------- bindable state ----------
    bool _signedIn, _busy, _edgeWarning, _showLog, _bannerIsError, _noMatches, _resettingNetwork;
    int _troubleshootTab;
    string _username = "", _signInError = "", _statusText = IdleText, _exitText = "", _upText = "", _downText = "",
           _accountText = "", _filter = "", _banner = "", _lastError = "", _diagnosticsText = "", _engineLogText = "";
    string? _engineVersion;
    CaptchaChallenge? _captcha;
    TunnelStatus _status = TunnelStatus.Disconnected;
    DataCenterItem? _selected;

    public ObservableCollection<LocationItem> Locations { get; } = new();
    public ICollectionView LocationsView { get; }

    public bool SignedIn { get => _signedIn; set => Set(ref _signedIn, value); }
    public bool Busy { get => _busy; set => Set(ref _busy, value); }
    public string Username { get => _username; set { if (Set(ref _username, value)) OnPropertyChanged(nameof(Initial)); } }
    public string SignInError { get => _signInError; set => Set(ref _signInError, value); }
    public CaptchaChallenge? Captcha { get => _captcha; set { Set(ref _captcha, value); OnPropertyChanged(nameof(CaptchaVisible)); } }
    public bool CaptchaVisible => Captcha != null;

    public TunnelStatus Status
    {
        get => _status;
        set
        {
            if (!Set(ref _status, value)) return;
            OnPropertyChanged(nameof(IsActive));
            OnPropertyChanged(nameof(ConnectButtonText));
            OnPropertyChanged(nameof(StatusLevel));
            OnPropertyChanged(nameof(StatusTitle));
            OnPropertyChanged(nameof(ShowGlow));
            OnPropertyChanged(nameof(ServerCountry));
            OnPropertyChanged(nameof(ServerText));
            OnPropertyChanged(nameof(ShowSwitch));
            OnPropertyChanged(nameof(Subtitle));
        }
    }
    public string StatusTitle => Status switch
    {
        TunnelStatus.Connected => "Protected",
        TunnelStatus.Connecting => "Connecting…",
        TunnelStatus.Reconnecting => "Reconnecting…",
        TunnelStatus.NotProtected => "Not Protected",
        TunnelStatus.Disconnecting => "Disconnecting…",
        TunnelStatus.Switching => "Switching…",
        TunnelStatus.Error => "Couldn't Connect",
        _ => "Not Connected",
    };
    /// <summary>Tunnel is up or being brought up (kill switch engaged).</summary>
    public bool IsActive => Status is TunnelStatus.Connected or TunnelStatus.Connecting or TunnelStatus.Reconnecting or TunnelStatus.NotProtected or TunnelStatus.Switching;
    public string ConnectButtonText => IsActive ? "Disconnect" : "Connect";
    /// <summary>The status card's bottom glow: green when connected, amber while reconnecting (colour is picked in the view).</summary>
    public bool ShowGlow => Status is TunnelStatus.Connected or TunnelStatus.Reconnecting or TunnelStatus.Switching;
    /// <summary>0 off, 1 working, 2 connected, 3 blocked/problem, 4 NOT protected.</summary>
    public int StatusLevel => Status switch
    {
        TunnelStatus.Connected => 2,
        TunnelStatus.Connecting or TunnelStatus.Disconnecting or TunnelStatus.Switching => 1,
        TunnelStatus.Reconnecting or TunnelStatus.Error => 3,
        TunnelStatus.NotProtected => 4,
        _ => 0,
    };
    const string IdleText = "Pick a server and connect to send every app on this PC through Windscribe.";
    public string StatusText { get => _statusText; set { if (Set(ref _statusText, value)) OnPropertyChanged(nameof(Subtitle)); } }
    public string ExitText { get => _exitText; set { if (Set(ref _exitText, value)) OnPropertyChanged(nameof(Subtitle)); } }
    public string UpText { get => _upText; set => Set(ref _upText, value); }
    public string DownText { get => _downText; set => Set(ref _downText, value); }
    public string AccountText { get => _accountText; set => Set(ref _accountText, value); }

    // ----- compact main screen and info screen -----
    string _upRate = "", _downRate = "", _sessionDown = "—", _sessionUp = "—", _planText = "", _usageText = "", _usageDetail = "";
    double _usageFraction;
    bool _usageUnlimited, _usageKnown;
    /// <summary>The line under the status title: where traffic exits while connected, otherwise what's going on.</summary>
    public string Subtitle => IsActive && ExitText.Length > 0 ? ExitText : StatusText;
    public string UpRate { get => _upRate; set => Set(ref _upRate, value); }
    public string DownRate { get => _downRate; set => Set(ref _downRate, value); }
    public string SessionDown { get => _sessionDown; set => Set(ref _sessionDown, value); }
    public string SessionUp { get => _sessionUp; set => Set(ref _sessionUp, value); }
    public string Initial => Username.Trim() is { Length: > 0 } u ? char.ToUpperInvariant(u[0]).ToString() : "?";
    public string PlanText { get => _planText; set => Set(ref _planText, value); }
    /// <summary>"4.21 GB of 10 GB" (or "4.21 GB used" when unlimited).</summary>
    public string UsageText { get => _usageText; set => Set(ref _usageText, value); }
    public string UsageDetail { get => _usageDetail; set => Set(ref _usageDetail, value); }
    /// <summary>0..1 of the monthly allowance (0 when unlimited or unknown).</summary>
    public double UsageFraction { get => _usageFraction; set => Set(ref _usageFraction, value); }
    public bool UsageUnlimited { get => _usageUnlimited; set => Set(ref _usageUnlimited, value); }
    public bool UsageKnown { get => _usageKnown; set => Set(ref _usageKnown, value); }
    public bool EdgeWarning { get => _edgeWarning; set => Set(ref _edgeWarning, value); }
    public string Banner { get => _banner; set { if (Set(ref _banner, value) && value.Length == 0) BannerIsError = false; } }
    public bool BannerIsError { get => _bannerIsError; set => Set(ref _bannerIsError, value); }
    public bool ResettingNetwork { get => _resettingNetwork; set { if (Set(ref _resettingNetwork, value)) OnPropertyChanged(nameof(ResetNetworkLabel)); } }
    public string ResetNetworkLabel => ResettingNetwork ? "Resetting…" : "Reset network";
    /// <summary>The Troubleshoot panel (activity log, engine log, diagnostics) is open.</summary>
    public bool ShowLog { get => _showLog; set => Set(ref _showLog, value); }
    /// <summary>0 activity, 1 engine log, 2 diagnostics.</summary>
    public int TroubleshootTab { get => _troubleshootTab; set { if (Set(ref _troubleshootTab, value)) RefreshTroubleshoot(); } }
    public string LogText => AppLog.Text;
    public string EngineLogText { get => _engineLogText; private set => Set(ref _engineLogText, value); }
    public string DiagnosticsText { get => _diagnosticsText; private set => Set(ref _diagnosticsText, value); }
    /// <summary>Most recent error the user should know about (shown in diagnostics).</summary>
    public string LastError { get => _lastError; set => Set(ref _lastError, value); }
    public string VersionText => "Access " + App.Version;
    public bool NoMatches { get => _noMatches; private set => Set(ref _noMatches, value); }

    public string Filter
    {
        get => _filter;
        set { if (Set(ref _filter, value)) { LocationsView.Refresh(); UpdateNoMatches(); } }
    }
    void UpdateNoMatches() => NoMatches = Locations.Count > 0 && LocationsView.IsEmpty;

    ServerSortMode _sortMode;
    /// <summary>Order of the server list (countries, and the cities inside each). Remembered between runs.</summary>
    public ServerSortMode SortMode
    {
        get => _sortMode;
        set { if (Set(ref _sortMode, value)) { ApplySort(); SaveSetting("sortMode", (int)value); } }
    }

    public DataCenterItem? Selected
    {
        get => _selected;
        set
        {
            var old = _selected;
            if (!Set(ref _selected, value)) return;
            if (old != null) old.IsSelected = false;
            if (value != null) value.IsSelected = true;
            OnPropertyChanged(nameof(ServerCountry)); OnPropertyChanged(nameof(ServerText));
            OnPropertyChanged(nameof(ShowSwitch)); OnPropertyChanged(nameof(SwitchToolTip));
        }
    }

    /// <summary>Picks a server from the picker. It doesn't connect: Connect (or Switch, while connected) does.</summary>
    public void SelectServer(DataCenterItem dc)
    {
        Selected = dc;
        SaveSelection(dc.Model.Id);
    }

    /// <summary>The city a country starts on: the one already picked there, else the fastest.</summary>
    public static DataCenterItem StartingCity(LocationItem loc, DataCenterItem? selected) =>
        selected != null && selected.Parent == loc ? selected : loc.DataCenters.OrderBy(d => d.PingMs ?? int.MaxValue).ThenBy(d => d.Name).First();

    DateTime _pingsMeasured = DateTime.MinValue;
    /// <summary>Debug UI preview: sample data only, never touch the network.</summary>
    internal bool PreviewMode { get => _previewMode; set { _previewMode = value; if (value) SettingsReadOnly = true; } }
    bool _previewMode;
    bool _measuringPings;

    /// <summary>Re-measures latency when the picker opens, if the numbers are over a minute old.</summary>
    public void RefreshPingsIfStale()
    {
        if (PreviewMode) return;
        if (!_measuringPings && Locations.Count > 0 && DateTime.UtcNow - _pingsMeasured > TimeSpan.FromSeconds(60)) _ = MeasurePingsAsync();
    }

    // Server the tunnel is using (or bringing up). The controller knows it once its engines are up (and
    // after a reattach or a server switch); while connecting, it's the one ConnectAsync was given.
    ConnectTarget? _activeTarget;
    ConnectTarget? ActiveTarget => IsActive ? _tunnel.CurrentTarget ?? _activeTarget : null;
#if DEBUG
    /// <summary>Debug UI preview: pretend the tunnel runs on the picked server, so Switch only shows for another one.</summary>
    internal void UseSelectedAsActiveForPreview()
    {
        _activeTarget = Selected is { } dc ? TargetFor(dc) : null;
        OnPropertyChanged(nameof(ShowSwitch));
    }
#endif

    /// <summary>Connected, and a different server is picked in the list: offer to move the tunnel there.</summary>
    public bool ShowSwitch => IsActive && Status != TunnelStatus.Connecting && Selected != null && Selected.Model.Id != ActiveTarget?.DataCenterId;
    public string SwitchToolTip => Selected == null ? "" :
        $"Move the tunnel to {Selected.Parent.Name} – {Selected.Name}. It stays up while it switches, so nothing goes out unprotected.";

    // The server box: the server in use while connected, otherwise the one picked in the list.
    // Windows fonts have no flag glyphs; the view turns the country code into a bundled flag image.
    public string ServerCountry => ActiveTarget?.CountryCode ?? Selected?.Parent.CountryCode ?? "";
    public string ServerText => ActiveTarget is { } t ? $"{t.LocationName} – {t.DataCenterName}"
        : Selected == null ? "Select a server" : $"{Selected.Parent.Name} – {Selected.Name}";

    // ---------- commands ----------
    public RelayCommand SignInCommand { get; }
    public RelayCommand ToggleConnectCommand { get; }
    public RelayCommand SwitchCommand { get; }
    public RelayCommand RefreshPingsCommand { get; }
    public RelayCommand SignOutCommand { get; }
    public RelayCommand ResetNetworkCommand { get; }
    public RelayCommand ToggleLogCommand { get; }
    public RelayCommand CancelCaptchaCommand { get; }
    public RelayCommand OpenLogFolderCommand { get; }
    public RelayCommand CopyDiagnosticsCommand { get; }
    public RelayCommand RefreshTroubleshootCommand { get; }
    public RelayCommand DismissBannerCommand { get; }

    public MainViewModel()
    {
        var engine = Path.Combine(AppContext.BaseDirectory, "engine", "sing-box.exe");
        _tunnel = new TunnelController(engine);
        _tunnel.Log += AppendLog;
        AppLog.SetRedactor(RedactSecrets);
        AppLog.Changed += () => Ui(() => OnPropertyChanged(nameof(LogText)));
        _tunnel.StatusChanged += (s, m) => Ui(() => { if (ShowLog) RefreshTroubleshoot(); Status = s; if (m != null) StatusText = m; if (s == TunnelStatus.Connected) _ = RefreshExitAsync(); if (s == TunnelStatus.Disconnected) { _activeTarget = null; ExitText = ""; UpText = DownText = UpRate = DownRate = ""; EdgeWarning = false; } });
        _tunnel.Traffic += t => Ui(() =>
        {
            UpText = $"↑ {Rate(t.UploadPerSec)}   ({Size(t.UploadTotal)})";
            DownText = $"↓ {Rate(t.DownloadPerSec)}   ({Size(t.DownloadTotal)})";
            UpRate = Rate(t.UploadPerSec);
            DownRate = Rate(t.DownloadPerSec);
            SessionUp = Size(t.UploadTotal);
            SessionDown = Size(t.DownloadTotal);
        });
        _tunnel.EdgeDoubleProxy += on => Ui(() => EdgeWarning = on);

        LocationsView = CollectionViewSource.GetDefaultView(Locations);
        LocationsView.Filter = o => o is LocationItem l && (Filter.Length == 0
            || l.Name.Contains(Filter, StringComparison.OrdinalIgnoreCase)
            || l.CountryCode.Equals(Filter, StringComparison.OrdinalIgnoreCase)
            || l.DataCenters.Any(d => d.Name.Contains(Filter, StringComparison.OrdinalIgnoreCase)));
        if (ReadSettings().TryGetValue("sortMode", out var sort) && Enum.IsDefined(typeof(ServerSortMode), sort))
            _sortMode = (ServerSortMode)sort;

        SignInCommand = new RelayCommand(p => SignInAsync(p as string ?? ""), _ => !Busy);
        ToggleConnectCommand = new RelayCommand(_ => ToggleConnectAsync(), _ => SignedIn && (IsActive || Selected != null) && Status != TunnelStatus.Disconnecting);
        SwitchCommand = new RelayCommand(_ => SwitchAsync(), _ => SignedIn && ShowSwitch && Status is TunnelStatus.Connected or TunnelStatus.Reconnecting);
        RefreshPingsCommand = new RelayCommand(_ => MeasurePingsAsync());
        SignOutCommand = new RelayCommand(_ => SignOutAsync());
        ResetNetworkCommand = new RelayCommand(_ => ResetNetworkAsync());
        ToggleLogCommand = new RelayCommand(() => { ShowLog = !ShowLog; if (ShowLog) RefreshTroubleshoot(); });
        CancelCaptchaCommand = new RelayCommand(() => { Captcha = null; _pendingLogin = null; Busy = false; });
        OpenLogFolderCommand = new RelayCommand(() => { Directory.CreateDirectory(AppPaths.DataDir); Process.Start("explorer.exe", AppPaths.DataDir); });
        CopyDiagnosticsCommand = new RelayCommand(_ => CopyDiagnosticsAsync());
        RefreshTroubleshootCommand = new RelayCommand(RefreshTroubleshoot);
        DismissBannerCommand = new RelayCommand(() => Banner = "");
    }

    // ---------- startup ----------

    public async Task InitializeAsync()
    {
        AppendLog($"Access {App.Version} started (admin: {IsAdmin()}, Windows {Environment.OSVersion.Version}, engine {(File.Exists(_tunnel.EnginePath) ? "found" : "MISSING")}).");
        _stored = _secrets.Load();
        if (_stored == null)
        {
            // A tunnel may still be running from before (e.g. secrets cleared). Don't leave the user stuck.
            if (_tunnel.HasOrphanedEngine() && MessageBox.Show(
                    "A tunnel from an earlier session is still running, so traffic is still going through Windscribe (or blocked).\n\nStop it now and restore your normal connection?",
                    "Access", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
                await _tunnel.StopOrphanedEngineAsync();
            return;
        }
        Username = _stored.Username;
        SignedIn = true;
        var creds = new ProxyCredentials(_stored.ProxyUsername, _stored.ProxyPassword);
        if (_tunnel.TryReattach(creds))
            Banner = "The tunnel was still running from last time, so you stayed protected. Disconnect to restore normal internet.";
        await LoadAccountAsync();
    }

    async Task LoadAccountAsync()
    {
        try
        {
            Busy = true;
            _session = await _api.GetSessionAsync(_stored!.SessionAuthHash);
            UpdateAccountText();
            var locs = await _api.GetServerListAsync(_session);
            Locations.Clear();
            for (var i = 0; i < locs.Count; i++) Locations.Add(new LocationItem(locs[i], i));
            ApplySort();
            _tunnel.KnownProxyHosts = locs.SelectMany(l => l.DataCenters).SelectMany(d => d.Hosts).Select(h => h.Hostname)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            UpdateNoMatches();
            RestoreSelection();
            AppendLog($"Loaded {locs.Count} locations.");
            _ = MeasurePingsAsync();
        }
        catch (WindscribeApiException ex) when (IsSessionInvalid(ex))
        {
            AppendLog("Session expired: " + ex.Message);
            if (!IsActive) { _secrets.Clear(); SignedIn = false; SignInError = "Your session expired. Please sign in again."; }
        }
        catch (Exception ex) { ReportError("Couldn't reach Windscribe: " + ex.Message); }
        finally { Busy = false; }
    }

    static bool IsSessionInvalid(WindscribeApiException ex) =>
        ex.ErrorCode is "701" or "702" || ex.Message.Contains("session", StringComparison.OrdinalIgnoreCase) && ex.Message.Contains("invalid", StringComparison.OrdinalIgnoreCase);

    // ---------- sign in ----------

    async Task SignInAsync(string password)
    {
        SignInError = "";
        if (string.IsNullOrWhiteSpace(Username) || password.Length == 0) { SignInError = "Enter your Windscribe username and password."; return; }
        Busy = true;
        try
        {
            var tok = await _api.RequestAuthTokenAsync(Username.Trim(), password);
            if (tok.Captcha != null)
            {
                _pendingLogin = (Username.Trim(), password, tok.Token);
                Captcha = tok.Captcha; // the window shows the puzzle; the user drags it
                return;              // stays Busy until the captcha is submitted or cancelled
            }
            await FinishSignInAsync(Username.Trim(), password, tok.Token, null, null);
        }
        catch (Exception ex) { SignInError = ex.Message; AppendLog("Sign-in failed: " + ex.Message); Busy = false; }
    }

    /// <summary>Called by the captcha control when the user releases the slider.</summary>
    public async Task SubmitCaptchaAsync(int solution, CaptchaTrail trail)
    {
        if (_pendingLogin is not { } p) return;
        Captcha = null;
        try { await FinishSignInAsync(p.User, p.Pass, p.Token, solution, trail); }
        catch (Exception ex) { SignInError = ex.Message + " — try again."; AppendLog("Sign-in (puzzle) failed: " + ex.Message); Busy = false; }
        finally { _pendingLogin = null; }
    }

    async Task FinishSignInAsync(string user, string pass, string? token, int? solution, CaptchaTrail? trail)
    {
        try
        {
            var session = await _api.CreateSessionAsync(user, pass, token, solution, trail);
            if (string.IsNullOrEmpty(session.SessionAuthHash)) throw new WindscribeApiException("Sign-in returned no session.");
            var creds = await _api.GetServerCredentialsAsync(session.SessionAuthHash);
            _stored = new StoredSecrets(session.Username.Length > 0 ? session.Username : user, session.SessionAuthHash, creds.Username, creds.Password);
            _secrets.Save(_stored);
            _session = session;
            SignedIn = true;
            AppendLog($"Signed in as {_stored.Username}.");
            await LoadAccountAsync();
        }
        finally { Busy = false; }
    }

    async Task SignOutAsync()
    {
        if (IsActive) await _tunnel.DisconnectAsync();
        if (_stored != null) await _api.DeleteSessionAsync(_stored.SessionAuthHash);
        _secrets.Clear();
        _stored = null; _session = null;
        Selected = null;
        Locations.Clear();
        SignedIn = false;
        AppendLog("Signed out.");
    }

    // ---------- connect ----------

    async Task ToggleConnectAsync()
    {
        Banner = "";
        if (IsActive) { await _tunnel.DisconnectAsync(); return; }
        LastError = "";
        if (Selected == null || _stored == null) return;
        try
        {
            var creds = await ProxyCredentialsAsync();
            var dc = Selected;
            SaveSelection(dc.Model.Id);
            _activeTarget = TargetFor(dc);
            await _tunnel.ConnectAsync(_activeTarget, creds);
        }
        catch (Exception ex)
        {
            await _tunnel.DisconnectAsync();
            Status = TunnelStatus.Error;
            StatusText = "The reason is shown below. Troubleshoot has the full log.";
            ReportError("Connect failed: " + ex.Message);
        }
    }

    /// <summary>Moves the running tunnel to the server picked in the list, without taking it down.</summary>
    async Task SwitchAsync()
    {
        Banner = "";
        if (Selected is not { } dc || _stored == null) return;
        try
        {
            // Bounded: with the current server down, Windscribe's API may not answer, and that is
            // exactly when switching matters.
            var creds = await ProxyCredentialsAsync(TimeSpan.FromSeconds(4));
            var target = TargetFor(dc);
            await _tunnel.SwitchAsync(target, creds);
            _activeTarget = target;
            SaveSelection(dc.Model.Id);
        }
        catch (OperationCanceledException) { AppendLog("Server switch cancelled."); }   // e.g. Disconnect pressed meanwhile
        // The tunnel is still up on the previous server (or still blocked, if that one is down).
        catch (Exception ex) { ReportError("Couldn't switch servers: " + ex.Message); }
        finally
        {
            OnPropertyChanged(nameof(ServerCountry)); OnPropertyChanged(nameof(ServerText)); OnPropertyChanged(nameof(ShowSwitch));
        }
    }

    static ConnectTarget TargetFor(DataCenterItem dc) =>
        new(dc.Parent.Name, dc.Parent.CountryCode, dc.Model.Id, dc.Name, dc.Model.TunnelHostnames);

    /// <summary>Fresh proxy credentials (they can rotate); the saved ones if Windscribe can't be reached.</summary>
    async Task<ProxyCredentials> ProxyCredentialsAsync(TimeSpan? timeout = null)
    {
        var creds = new ProxyCredentials(_stored!.ProxyUsername, _stored.ProxyPassword);
        try
        {
            using var cts = new CancellationTokenSource(timeout ?? Timeout.InfiniteTimeSpan);
            var fresh = await _api.GetServerCredentialsAsync(_stored.SessionAuthHash, cts.Token);
            if (fresh != creds) { creds = fresh; _stored = _stored with { ProxyUsername = fresh.Username, ProxyPassword = fresh.Password }; _secrets.Save(_stored); }
        }
        catch (Exception ex) { AppendLog("Using saved proxy credentials (" + ex.Message + ")"); }
        return creds;
    }

    async Task RefreshExitAsync()
    {
        ExitText = "Checking your public IP…";
        var info = await _tunnel.GetExitInfoAsync();
        if (info != null) AppendLog($"Public IP through the tunnel: {info.Ip} ({info.City}, {info.Country}).");
        else AppendLog("Couldn't check the public IP through the tunnel (ipinfo.io unreachable).");
        ExitText = info == null ? "Public IP: couldn't check" : $"Public IP {info.Ip}  ·  {string.Join(", ", new[] { info.City, info.Country }.Where(s => !string.IsNullOrEmpty(s)))}";
        if (_stored != null && _session != null)
            try { _session = await _api.GetSessionAsync(_stored.SessionAuthHash); UpdateAccountText(); } catch { }
    }

    async Task ResetNetworkAsync()
    {
        // The reset itself is usually instant, which made the button feel like it did nothing. Show
        // "Resetting…" for at least 1.5 s; the delay runs alongside the real work, not after it.
        ResettingNetwork = true;
        var minimum = Task.Delay(1500);
        try
        {
            await _tunnel.DisconnectAsync();
            // Off the UI thread so the window keeps painting while ipconfig runs.
            await Task.Run(() =>
            {
                try { Process.Start(new ProcessStartInfo("ipconfig", "/flushdns") { CreateNoWindow = true, UseShellExecute = false })?.WaitForExit(5000); } catch { }
            });
            await minimum;
        }
        finally { ResettingNetwork = false; }
        Banner = "Tunnel stopped and DNS cache flushed. Your normal connection is back.";
        AppendLog("Network reset.");
    }

    // ---------- pings ----------

    async Task MeasurePingsAsync()
    {
        if (_measuringPings) return;
        _measuringPings = true;
        try { await MeasureAllAsync(); }
        finally { _measuringPings = false; _pingsMeasured = DateTime.UtcNow; }
    }

    async Task MeasureAllAsync()
    {
        var all = Locations.SelectMany(l => l.DataCenters).ToList();
        foreach (var d in all) d.Measuring = true;
        using var gate = new SemaphoreSlim(16);
        await Task.WhenAll(all.Select(async d =>
        {
            await gate.WaitAsync();
            try { d.PingMs = await LatencyProbe.MeasureBestAsync(d.Model.TunnelHostnames); }
            finally { gate.Release(); Ui(() => d.Measuring = false); }
        }));
        AppendLog($"Latency measured for {all.Count(d => d.PingMs.HasValue)}/{all.Count} data centers.");
        // Re-sort once at the end rather than as each ping lands, so the list doesn't keep jumping.
        if (SortMode == ServerSortMode.Ping) Ui(ApplySort);
    }

    // ---------- sorting ----------

    void ApplySort()
    {
        var cities = ServerSort.Comparer<DataCenterItem>(SortMode, d => d.Name, d => d.PingMs, d => d.Index);
        var countries = ServerSort.Comparer<LocationItem>(SortMode, l => l.Name, l => l.BestPing, l => l.Index);
        foreach (var l in Locations) Reorder(l.DataCenters, cities);
        Reorder(Locations, countries);
    }

    /// <summary>Sorts in place with Move, so the tree keeps its rows (expanded countries, selection) instead of rebuilding.</summary>
    static void Reorder<T>(ObservableCollection<T> items, IComparer<T> order)
    {
        var sorted = items.OrderBy(x => x, order).ToList();
        for (var i = 0; i < sorted.Count; i++)
        {
            var from = items.IndexOf(sorted[i]);
            if (from != i) items.Move(from, i);
        }
    }

    // ---------- helpers ----------

    void UpdateAccountText()
    {
        if (_session == null) return;
        PlanText = _session.Unlimited ? "Pro · unlimited" : _session.IsPremium ? "Pro" : "Free";
        UsageKnown = _session.TrafficUsed >= 0;
        UsageUnlimited = _session.Unlimited;
        if (_session.Unlimited)
        {
            UsageFraction = 0;
            UsageText = Size(_session.TrafficUsed) + " used";
            UsageDetail = "No monthly limit";
        }
        else
        {
            UsageFraction = _session.TrafficMax > 0 ? Math.Clamp((double)_session.TrafficUsed / _session.TrafficMax, 0, 1) : 0;
            UsageText = $"{Size(_session.TrafficUsed)} of {Size(_session.TrafficMax)}";
            UsageDetail = _session.TrafficMax > 0 ? $"{Size(Math.Max(0, _session.TrafficMax - _session.TrafficUsed))} left this month" : "";
        }
        AccountText = _session.Unlimited
            ? $"{_session.Username} · Pro · {Size(_session.TrafficUsed)} used this month (unlimited)"
            : $"{_session.Username} · {(_session.IsPremium ? "Pro" : "Free")} · {Size(_session.TrafficUsed)} of {Size(_session.TrafficMax)} used this month";
    }

    void RestoreSelection()
    {
        try
        {
            int? id = ReadSettings().TryGetValue("lastDataCenter", out var saved) ? saved : null;
            var match = Locations.SelectMany(l => l.DataCenters).FirstOrDefault(d => d.Model.Id == (id ?? _tunnel.CurrentTarget?.DataCenterId));
            if (match != null) { Selected = match; match.Parent.IsExpanded = true; }
        }
        catch { }
    }

    void SaveSelection(int id) => SaveSetting("lastDataCenter", id);

    /// <summary>settings.json: a flat map of small integers (sortMode, lastDataCenter, theme).</summary>
    public static Dictionary<string, int> ReadSettings()
    {
        try
        {
            if (File.Exists(SettingsPath))
                return JsonSerializer.Deserialize<Dictionary<string, int>>(File.ReadAllText(SettingsPath)) ?? new();
        }
        catch { }
        return new();
    }

    /// <summary>Debug previews: never write the real settings file.</summary>
    internal static bool SettingsReadOnly { get; set; }

    public static void SaveSetting(string key, int value)
    {
        if (SettingsReadOnly) return;
        try
        {
            var settings = ReadSettings();
            settings[key] = value;
            Directory.CreateDirectory(AppPaths.DataDir);
            File.WriteAllText(SettingsPath, JsonSerializer.Serialize(settings));
        }
        catch { }
    }

    static void AppendLog(string line) => AppLog.Write(line);

    void ReportError(string message)
    {
        AppendLog("ERROR: " + message);
        LastError = message;
        Banner = message;
        BannerIsError = true;
    }

    string RedactSecrets(string text)
    {
        text = _tunnel.Redact(text);
        var hash = _stored?.SessionAuthHash;
        return string.IsNullOrEmpty(hash) ? text : text.Replace(hash, "***");
    }

    // ---------- troubleshooting ----------

    void RefreshTroubleshoot()
    {
        EngineLogText = EngineLogs(200) is { Length: > 0 } t ? t : "The engine hasn't written a log yet. It starts when you connect.";
        DiagnosticsText = BuildDiagnostics();
        if (_engineVersion == null) _ = LoadEngineVersionAsync();
    }

    /// <summary>The tunnel engine's log, then the log of the engine for the current server.</summary>
    string EngineLogs(int lines)
    {
        var front = _tunnel.TailLog(lines);
        var server = _tunnel.TailUpstreamLog(lines);
        if (server.Length == 0) return front;
        return $"== Tunnel engine ==\n{(front.Length > 0 ? front : "(empty)")}\n\n== Server engine ==\n{server}";
    }

    async Task LoadEngineVersionAsync()
    {
        _engineVersion = "checking…";
        try
        {
            if (!File.Exists(_tunnel.EnginePath)) _engineVersion = "not found";
            else
            {
                var psi = new ProcessStartInfo(_tunnel.EnginePath, "version") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
                using var p = Process.Start(psi)!;
                var output = await p.StandardOutput.ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(5));
                _engineVersion = output.Split('\n').FirstOrDefault()?.Trim() is { Length: > 0 } v ? v : "unknown";
            }
        }
        catch (Exception ex) { _engineVersion = "couldn't run: " + ex.Message; }
        Ui(() => DiagnosticsText = BuildDiagnostics());
    }

    /// <summary>A plain-text report for support. Contains no passwords, session tokens or API secrets.</summary>
    string BuildDiagnostics()
    {
        static string Local(DateTime? utc) => utc is { } u ? u.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") : "—";
        var t = _tunnel;
        var sb = new StringBuilder();
        sb.AppendLine("== Access diagnostics ==");
        sb.AppendLine($"Generated:         {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"App version:       {App.Version}");
        sb.AppendLine($"Windows:           {Environment.OSVersion.VersionString} ({(Environment.Is64BitOperatingSystem ? "64-bit" : "32-bit")})");
        sb.AppendLine($"Running as admin:  {IsAdmin()}");
        sb.AppendLine($"App folder:        {AppContext.BaseDirectory}");
        sb.AppendLine($"Data folder:       {AppPaths.DataDir}");
        sb.AppendLine($"App log:           {AppLog.FilePath}");
        sb.AppendLine($"Engine log:        {t.LogPath}");
        sb.AppendLine($"Server engine log: {t.UpstreamLogPath ?? "—"}");
        sb.AppendLine();
        sb.AppendLine("-- Engine (sing-box) --");
        sb.AppendLine($"Path:              {t.EnginePath}");
        sb.AppendLine($"Present:           {File.Exists(t.EnginePath)}");
        sb.AppendLine($"Version:           {_engineVersion ?? "checking…"}");
        sb.AppendLine($"Process ID:        {t.EnginePid?.ToString() ?? "— (not running)"}");
        sb.AppendLine($"Started:           {Local(t.EngineStartedUtc)}");
        sb.AppendLine($"Local ports:       API {t.ApiPort?.ToString() ?? "—"}, probe {t.ProbePort?.ToString() ?? "—"}");
        sb.AppendLine($"Server engine:     {(t.UpstreamPid is { } up ? $"PID {up}, port {t.UpstreamPort}, started {Local(t.UpstreamStartedUtc)}" : "— (not running)")}");
        sb.AppendLine($"Restarts:          {t.EngineRestarts}");
        sb.AppendLine($"Windscribe app:    {(Process.GetProcessesByName("Windscribe").Length > 0 ? "RUNNING (conflicts with Access)" : "not running")}");
        sb.AppendLine();
        sb.AppendLine("-- Tunnel --");
        sb.AppendLine($"Status:            {Status} — {StatusText}");
        sb.AppendLine($"Target:            {(t.CurrentTarget is { } ct ? $"{ct.LocationName} ({ct.CountryCode}) – {ct.DataCenterName}, data center #{ct.DataCenterId}" : "—")}");
        sb.AppendLine($"Servers:           {(t.ResolvedHosts.Count > 0 ? string.Join(", ", t.ResolvedHosts) : "—")}");
        sb.AppendLine($"Last health check: {(t.LastHealthOk is { } ok ? $"{(ok ? "OK" : "FAILED")} at {Local(t.LastHealthCheckUtc)}" : "—")}");
        sb.AppendLine($"Public IP:         {(ExitText.Length > 0 ? ExitText : "—")}");
        sb.AppendLine($"Edge double-proxy: {(EdgeWarning ? "YES" : "no")}");
        sb.AppendLine($"Traffic:           {(DownText.Length > 0 ? DownText + "   " + UpText : "—")}");
        sb.AppendLine();
        sb.AppendLine("-- Account --");
        sb.AppendLine($"Signed in:         {SignedIn}");
        sb.AppendLine($"Plan:              {(_session == null ? "—" : _session.Unlimited ? "Pro (unlimited)" : _session.IsPremium ? "Pro" : "Free")}");
        sb.AppendLine($"API domain:        {_api.WorkingDomain ?? "— (not contacted yet)"}");
        sb.AppendLine($"Locations loaded:  {Locations.Count} ({Locations.Sum(l => l.DataCenters.Count)} data centers, {Locations.Sum(l => l.DataCenters.Count(d => d.PingMs.HasValue))} answered ping)");
        sb.AppendLine();
        sb.AppendLine("-- Errors --");
        sb.AppendLine($"Last app error:    {(LastError.Length > 0 ? LastError : "none")}");
        sb.AppendLine($"Last engine error: {(t.LastError is { Length: > 0 } e ? e : "none")}");
        return RedactSecrets(sb.ToString());
    }

    async Task CopyDiagnosticsAsync()
    {
        if (_engineVersion is null or "checking…") await LoadEngineVersionAsync();
        RefreshTroubleshoot();
        var report = DiagnosticsText
                     + "\n-- Activity log (last 80 lines) --\n" + AppLog.Tail(80)
                     + "\n\n-- Engine logs (last 80 lines each) --\n" + (EngineLogs(80) is { Length: > 0 } e ? e : "(empty)") + "\n";
        try
        {
            Clipboard.SetText(RedactSecrets(report));
            BannerIsError = false;
            Banner = "Diagnostics copied to the clipboard, with passwords and session tokens removed. Paste them into your bug report.";
        }
        catch (Exception ex) { ReportError("Couldn't copy to the clipboard: " + ex.Message); }
    }

    static void Ui(Action a)
    {
        var d = Application.Current?.Dispatcher;
        if (d == null || d.CheckAccess()) a(); else d.BeginInvoke(a);
    }

    static bool IsAdmin() =>
        new System.Security.Principal.WindowsPrincipal(System.Security.Principal.WindowsIdentity.GetCurrent())
            .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);

    static string Size(long b) => b < 0 ? "?" : b < 1024 * 1024 ? $"{b / 1024d:0} KB" : b < 1024L * 1024 * 1024 ? $"{b / 1048576d:0.0} MB" : $"{b / 1073741824d:0.00} GB";
    static string Rate(long bps) => bps < 1024 * 1024 ? $"{bps / 1024d:0} KB/s" : $"{bps / 1048576d:0.0} MB/s";

    /// <summary>For the close prompt.</summary>
    public Task DisconnectAsync() => _tunnel.DisconnectAsync();

    public void Dispose() { _tunnel.Dispose(); _api.Dispose(); }
}
