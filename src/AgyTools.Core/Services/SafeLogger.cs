using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace AgyTools.Core.Services;

public sealed partial class SafeLogger : IDisposable
{
    [GeneratedRegex(@"(https://[^\s""']+)\?[^\s""']+", RegexOptions.CultureInvariant)]
    private static partial Regex UrlQueryRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9_-])[A-Za-z0-9_-]{20,}\.[A-Za-z0-9_-]{20,}\.[A-Za-z0-9_-]{10,}(?![A-Za-z0-9_-])", RegexOptions.CultureInvariant)]
    private static partial Regex JwtRegex();

    [GeneratedRegex(@"(?i)(access_token|refresh_token|id_token|bot_token|authorization|antigravity-oauth-token)", RegexOptions.CultureInvariant)]
    private static partial Regex SensitiveFieldRegex();

    [GeneratedRegex(@"[A-Z0-9._%+\-]+@[A-Z0-9\-]+(?:\.[A-Z0-9\-]+)+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EmailRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9])[A-Za-z0-9+/=_-]{80,}(?![A-Za-z0-9])", RegexOptions.CultureInvariant)]
    private static partial Regex OpaqueRegex();

    private readonly object _sync = new();
    private readonly string _directory;
    private bool _disposed;

    public SafeLogger(string logsDirectory)
    {
        _directory = Path.GetFullPath(logsDirectory);
    }

    public string LogsDirectory => _directory;
    public string LogPath => Path.Combine(_directory, $"app-{DateTime.Now:yyyyMMdd}.log");

    public void Info(string message) => Write("INFO", message);
    public void Warn(string message) => Write("WARN", message);
    public void Error(string operation, Exception ex) => Write("ERROR", $"{operation}: {ex.GetType().Name}: {ex.Message}");
    public void Error(string message) => Write("ERROR", message);

    private void Write(string level, string message)
    {
        var line = $"{DateTimeOffset.Now:O} [{level}] {Redact(message)}\n";
        lock (_sync)
        {
            if (_disposed) return;
            try
            {
                Directory.CreateDirectory(_directory);
                File.AppendAllText(LogPath, line, new UTF8Encoding(false));
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    public static string Redact(string value)
    {
        if (string.IsNullOrEmpty(value)) return value;
        var result = UrlQueryRegex().Replace(value, "$1?[redacted]");
        result = JwtRegex().Replace(result, "[redacted]");
        result = SensitiveFieldRegex().Replace(result, "[credential-field]");
        result = EmailRegex().Replace(result, match => EmailFingerprint(match.Value));
        result = OpaqueRegex().Replace(result, "[redacted]");
        return result;
    }

    public static string EmailFingerprint(string email)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(email.Trim().ToLowerInvariant()));
        return "email#" + Convert.ToHexString(hash)[..10].ToLowerInvariant();
    }

    public void Dispose()
    {
        lock (_sync) { _disposed = true; }
    }
}
