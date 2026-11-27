// Feasibility spike: proves the Windscribe extension's HTTPS proxies work from outside the browser,
// first with curl directly (test B) and then through sing-box (test C, the engine the app uses).
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Access.Core.Storage;
using Access.Core.Tunnel;
using Access.Core.Windscribe;

var root = FindRepoRoot();
var singBox = Path.Combine(root, "engine", "sing-box.exe");
var store = new SecretStore();
using var api = new WindscribeApi(domainCachePath: Path.Combine(AppPaths.DataDir, "api-domain.txt"));

Console.WriteLine("=== Access feasibility spike ===\n");

// ---- 2a: sign in (or reuse the saved session) ----
SessionInfo session;
ProxyCredentials creds;
var saved = store.Load();
if (saved != null && Ask($"Use the saved session for '{saved.Username}'? [Y/n] ", "y") == "y")
{
    session = await api.GetSessionAsync(saved.SessionAuthHash);
    creds = new ProxyCredentials(saved.ProxyUsername, saved.ProxyPassword);
}
else
{
    var user = Ask("Windscribe username: ", "");
    var pass = ReadPassword("Windscribe password: ");
    var tok = await api.RequestAuthTokenAsync(user, pass);
    Console.WriteLine($"[2a] API reachable via {api.WorkingDomain}. Secure token: {(tok.Token != null ? "yes" : "no")}. Captcha required: {(tok.Captcha != null ? "YES" : "no")}");
    if (tok.Captcha != null)
    {
        var dir = Path.Combine(Path.GetTempPath(), "access-captcha");
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, "background.png"), Convert.FromBase64String(tok.Captcha.BackgroundPngBase64));
        File.WriteAllBytes(Path.Combine(dir, "slider.png"), Convert.FromBase64String(tok.Captcha.SliderPngBase64));
        Console.WriteLine($"Windscribe asked for a slider captcha (images saved to {dir}). The app will show it for you to drag;");
        Console.WriteLine("the console spike can't. Try again in a few minutes, or report this result.");
        return 2;
    }
    session = await api.CreateSessionAsync(user, pass, tok.Token);
    Console.WriteLine($"[2a] Signed in as {session.Username}. Pro: {session.IsPremium}. Data: {Fmt(session.TrafficUsed)} / {(session.Unlimited ? "unlimited" : Fmt(session.TrafficMax))}");
    creds = await api.GetServerCredentialsAsync(session.SessionAuthHash);
    store.Save(new StoredSecrets(session.Username, session.SessionAuthHash, creds.Username, creds.Password));
    Console.WriteLine("[2a] Proxy credentials received and saved (DPAPI-encrypted).");
}

var locations = await api.GetServerListAsync(session);
Console.WriteLine($"[2a] Server list: {locations.Count} locations, {locations.Sum(l => l.DataCenters.Count)} data centers, {locations.Sum(l => l.DataCenters.Sum(d => d.Hosts.Count))} hosts.\n");
for (int i = 0; i < locations.Count; i++)
    Console.WriteLine($"  {i + 1,3}. {locations[i].Name} ({locations[i].CountryCode}) — {string.Join(", ", locations[i].DataCenters.Select(d => d.DisplayName))}");

var pick = Ask("\nPick a location number to test [1]: ", "1");
var loc = locations[Math.Clamp(int.TryParse(pick, out var n) ? n - 1 : 0, 0, locations.Count - 1)];
var dc = loc.DataCenters[0];
Console.WriteLine($"\nTesting {loc.Name} / {dc.DisplayName}: hosts {string.Join(", ", dc.Hosts.Select(h => h.Hostname))}");

var resolved = new List<ResolvedHost>();
foreach (var h in dc.Hosts)
{
    try
    {
        var ip = (await Dns.GetHostAddressesAsync(h.Hostname, AddressFamily.InterNetwork)).First();
        resolved.Add(new ResolvedHost(h.Hostname, ip.ToString()));
        Console.WriteLine($"  resolved {h.Hostname} -> {ip}");
    }
    catch (Exception ex) { Console.WriteLine($"  could not resolve {h.Hostname}: {ex.Message}"); }
}
if (resolved.Count == 0) { Console.WriteLine("No host resolved; stopping."); return 1; }

// ---- 2d: conflict check ----
if (Process.GetProcessesByName("Windscribe").Length > 0)
    Console.WriteLine("\n[2d] WARNING: the Windscribe desktop app is running. Close it (and its firewall) before using Access.");
else
    Console.WriteLine("\n[2d] Windscribe desktop app not running (service alone is fine).");

// ---- 2b: curl straight to the HTTPS proxy ----
Console.WriteLine("\n[2b] curl -> https://" + resolved[0].Hostname + ":443 -> ipinfo.io");
var cfgB = $"proxy = \"https://{resolved[0].Hostname}:443\"\nproxy-user = \"{creds.Username}:{creds.Password}\"\nurl = \"https://ipinfo.io/json\"\nsilent\nshow-error\nmax-time = 20\n";
var (codeB, outB) = await Run("curl.exe", "-K -", cfgB);
Console.WriteLine(codeB == 0 ? Indent(outB) : $"  FAILED (exit {codeB}): {outB.Trim()}");

// ---- 2c: through sing-box ----
Console.WriteLine("\n[2c] sing-box (mixed 127.0.0.1:20808 -> http+TLS outbound) -> ipinfo.io");
var cfgPath = Path.Combine(Path.GetTempPath(), $"access-spike-{Guid.NewGuid():N}.json");
string outC = "";
int codeC = -1;
try
{
    File.WriteAllText(cfgPath, SingBoxConfig.Build(new SingBoxOptions
    {
        Hosts = resolved, Credentials = creds, Mode = TunnelMode.ProbeOnly, ProbePort = 20808,
    }));
    var (chk, chkOut) = await Run(singBox, $"check -c \"{cfgPath}\"", null);
    Console.WriteLine(chk == 0 ? "  config check: OK" : $"  config check FAILED: {chkOut}");
    var sb = Process.Start(new ProcessStartInfo(singBox, $"run -c \"{cfgPath}\"")
    { UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true, CreateNoWindow = true })!;
    var sbLog = new StringBuilder();
    sb.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (sbLog) sbLog.AppendLine(e.Data); };
    sb.OutputDataReceived += (_, e) => { if (e.Data != null) lock (sbLog) sbLog.AppendLine(e.Data); };
    sb.BeginErrorReadLine(); sb.BeginOutputReadLine();
    await Task.Delay(1500);
    (codeC, outC) = await Run("curl.exe", "-sS --max-time 20 -x http://127.0.0.1:20808 https://ipinfo.io/json", null);
    Console.WriteLine(codeC == 0 ? Indent(outC) : $"  FAILED (exit {codeC}): {outC.Trim()}");
    try { sb.Kill(); } catch { }
    if (codeC != 0) { Console.WriteLine("  sing-box log:"); lock (sbLog) Console.WriteLine(Indent(Redact(sbLog.ToString(), creds))); }
}
finally { File.Delete(cfgPath); }

Console.WriteLine("\n=== Result ===");
Console.WriteLine($"2b curl direct to proxy : {(codeB == 0 ? "PASS" : "FAIL")}");
Console.WriteLine($"2c through sing-box     : {(codeC == 0 ? "PASS" : "FAIL")}");
Console.WriteLine($"Expected exit location  : {loc.Name} / {dc.City}  (compare with \"country\"/\"city\" above)");
return codeB == 0 && codeC == 0 ? 0 : 1;

// ---------------- helpers ----------------
static string Ask(string prompt, string def)
{
    Console.Write(prompt);
    var s = Console.ReadLine();
    return string.IsNullOrWhiteSpace(s) ? def : s.Trim().ToLowerInvariant() is var l && (l == "y" || l == "n") ? l : s.Trim();
}

static string ReadPassword(string prompt)
{
    Console.Write(prompt);
    var sb = new StringBuilder();
    while (true)
    {
        var k = Console.ReadKey(intercept: true);
        if (k.Key == ConsoleKey.Enter) break;
        if (k.Key == ConsoleKey.Backspace) { if (sb.Length > 0) { sb.Length--; Console.Write("\b \b"); } continue; }
        if (!char.IsControl(k.KeyChar)) { sb.Append(k.KeyChar); Console.Write('*'); }
    }
    Console.WriteLine();
    return sb.ToString();
}

static async Task<(int, string)> Run(string exe, string args, string? stdin)
{
    var p = Process.Start(new ProcessStartInfo(exe, args)
    {
        UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
        RedirectStandardInput = stdin != null, CreateNoWindow = true,
    })!;
    if (stdin != null) { await p.StandardInput.WriteAsync(stdin); p.StandardInput.Close(); }
    var o = p.StandardOutput.ReadToEndAsync();
    var e = p.StandardError.ReadToEndAsync();
    await p.WaitForExitAsync();
    return (p.ExitCode, (await o) + (await e));
}

static string Indent(string s) => string.Join("\n", s.Trim().Split('\n').Select(l => "  " + l.TrimEnd()));
static string Redact(string s, ProxyCredentials c) => s.Replace(c.Password, "***").Replace(c.Username, "***");
static string Fmt(long b) => b < 0 ? "?" : $"{b / 1024d / 1024 / 1024:0.00} GB";

static string FindRepoRoot()
{
    var d = new DirectoryInfo(AppContext.BaseDirectory);
    while (d != null && !File.Exists(Path.Combine(d.FullName, "Access.sln"))) d = d.Parent;
    return d?.FullName ?? throw new InvalidOperationException("Run from inside the repo.");
}
