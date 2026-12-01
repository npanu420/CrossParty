using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using PsApp.Core.Auth;

namespace PsApp.Windows;

internal static class SessionLog
{
    private static readonly object Gate = new();
    private static StreamWriter? _writer;
    public static bool IsEnabled => Volatile.Read(ref _writer) is not null;

    private static readonly Regex Credentials = new(
        """(?i)\b(?:Bearer\s+[\w.+/=-]+|eyJ[\w-]+\.[\w-]+\.[\w-]+)\b|(?i:("?(?:npsso|access_?token|refresh_?token|userToken|bridge_?token|x-psn-bridge-token|authorization|sessionData|handshakeKey|password|cookie|code_verifier|client_secret)"?\s*[:=]\s*)(?:"[^"\r\n]*"|[^\s,;&}]+))""",
        RegexOptions.Compiled);
    private static readonly Regex UrlParameters = new(
        """((?:https?|wss?)://[^\s"?#]+)[?#][^\s"]+""", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static string? Start()
    {
        var directory = Path.Combine(LocalStore.RepoRoot(), "out");
        var path = Path.Combine(directory, $"session-{DateTime.Now:yyyyMMdd-HHmmss}-{Environment.ProcessId}.log");
        try
        {
            Directory.CreateDirectory(directory);
            _writer = new StreamWriter(new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
            {
                AutoFlush = true,
            };
            Write("app", $"Started PID={Environment.ProcessId}, .NET={Environment.Version}");
            return path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Trace.TraceError(ex.Message);
            return null;
        }
    }

    public static void Write(string category, string message)
    {
        if (!IsEnabled) return;
        lock (Gate)
        {
            if (_writer is null) return;
            try
            {
                var safe = Credentials.Replace(UrlParameters.Replace(message, "$1?[omesso]"), "$1[omesso]");
                _writer.WriteLine($"{DateTimeOffset.Now:O} [{category}] {safe.Replace("\r", "").Replace("\n", "\\n")}");
            }
            catch (IOException ex) { Trace.TraceError(ex.Message); }
        }
    }

    public static void Stop()
    {
        lock (Gate)
        {
            try { _writer?.Dispose(); }
            catch (IOException ex) { Trace.TraceError(ex.Message); }
            _writer = null;
        }
    }
}
