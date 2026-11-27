using System.IO;
using System.Text;
using Access.Core.Storage;

namespace Access.Diagnostics;

/// <summary>
/// The app's activity log. Kept in memory for the Troubleshoot panel and also appended to
/// %APPDATA%\Access\access.log, so there is something to look at after a crash or restart.
/// </summary>
public static class AppLog
{
    const long MaxFileBytes = 1_000_000;
    static readonly object Gate = new();
    static readonly StringBuilder Buffer = new();
    static Func<string, string> _redact = s => s;

    public static string FilePath { get; } = Path.Combine(AppPaths.DataDir, "access.log");

    /// <summary>Raised (on any thread) after a line is added.</summary>
    public static event Action? Changed;

    /// <summary>Installed by the view model once it knows which secrets to hide.</summary>
    public static void SetRedactor(Func<string, string> redact) => _redact = redact;

    public static void Write(string line)
    {
        line = _redact(line);
        var stamped = DateTime.Now.ToString("HH:mm:ss  ") + line;
        lock (Gate)
        {
            Buffer.AppendLine(stamped);
            if (Buffer.Length > 40_000) Buffer.Remove(0, Buffer.Length - 30_000);
            try
            {
                Directory.CreateDirectory(AppPaths.DataDir);
                var fi = new FileInfo(FilePath);
                if (fi.Exists && fi.Length > MaxFileBytes) File.Move(FilePath, FilePath + ".old", overwrite: true);
                File.AppendAllText(FilePath, DateTime.Now.ToString("yyyy-MM-dd ") + stamped + Environment.NewLine);
            }
            catch { /* logging must never take the app down */ }
        }
        Changed?.Invoke();
    }

    public static string Text { get { lock (Gate) return Buffer.ToString(); } }

    /// <summary>Last <paramref name="lines"/> lines of the in-memory log.</summary>
    public static string Tail(int lines)
    {
        var all = Text.TrimEnd().Split('\n');
        return string.Join("\n", all.TakeLast(lines)).TrimEnd();
    }
}
