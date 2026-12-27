using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using AgyTools.Core.Models;

namespace AgyTools.Core.Services;

public sealed record RunningProcessInfo(int Pid, string Name, string? Path);
public sealed record AgyUpdateAvailability(string Status, string? LatestVersion = null);

public sealed class UpdaterService
{
    // Published by the official AGY Windows installer (antigravity.google/cli/install.ps1).
    private const string ManifestBaseUrl = "https://antigravity-cli-auto-updater-974169037036.us-central1.run.app/manifests/";
    private static readonly HttpClient DefaultReleaseClient = new()
    {
        Timeout = TimeSpan.FromSeconds(5),
        MaxResponseContentBufferSize = 16 * 1024,
    };

    private readonly StateStore _store;
    private readonly IAgyCliService _cli;
    private readonly SafeLogger _logger;
    private readonly Func<string?, List<RunningProcessInfo>> _processProvider;
    private readonly HttpClient _releaseClient;

    public UpdaterService(
        StateStore store,
        IAgyCliService cli,
        SafeLogger logger,
        Func<string?, List<RunningProcessInfo>>? processProvider = null,
        HttpClient? releaseClient = null)
    {
        _store = store;
        _cli = cli;
        _logger = logger;
        _processProvider = processProvider ?? ListRunningAgyProcesses;
        _releaseClient = releaseClient ?? DefaultReleaseClient;
    }

    public async Task<AgyUpdateAvailability> CheckAvailableUpdateAsync(string installedVersion, CancellationToken cancellationToken = default)
    {
        var platform = RuntimeInformation.OSArchitecture switch
        {
            Architecture.X64 => "windows_amd64",
            Architecture.Arm64 => "windows_arm64",
            _ => null,
        };
        // Build metadata does not affect comparison; prerelease versions are not compared to the stable channel.
        if (platform is null || !TryParseReleaseVersion(installedVersion.Split('+', 2)[0], out var installed))
            return new("unavailable");

        try
        {
            var json = await _releaseClient.GetStringAsync(ManifestBaseUrl + platform + ".json", cancellationToken);
            using var manifest = JsonDocument.Parse(json);
            if (manifest.RootElement.ValueKind != JsonValueKind.Object ||
                !manifest.RootElement.TryGetProperty("version", out var value) ||
                value.ValueKind != JsonValueKind.String ||
                !TryParseReleaseVersion(value.GetString(), out var latest))
                return new("unavailable");

            var order = latest.CompareTo(installed);
            return new(order > 0 ? "update_available" : order == 0 ? "up_to_date" : "local_newer", latest.ToString());
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException ||
                                   ex is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return new("unavailable");
        }
    }

    private static bool TryParseReleaseVersion(string? value, out Version version)
    {
        if (Version.TryParse(value, out var parsed) && parsed.Build >= 0 && parsed.Revision < 0)
        {
            version = parsed;
            return true;
        }
        version = null!;
        return false;
    }

    public static List<RunningProcessInfo> ListRunningAgyProcesses(string? targetExe = null)
    {
        var results = new List<RunningProcessInfo>();
        var targetNorm = string.IsNullOrWhiteSpace(targetExe) ? null : Path.GetFullPath(targetExe);
        var processes = Process.GetProcesses();
        try
        {
            foreach (var proc in processes)
            {
                try
                {
                    if (!proc.ProcessName.Equals("agy", StringComparison.OrdinalIgnoreCase)) continue;
                    string? path = null;
                    try { path = proc.MainModule?.FileName; } catch { }
                    if (targetNorm is null || path is null || path.Equals(targetNorm, StringComparison.OrdinalIgnoreCase))
                        results.Add(new RunningProcessInfo(proc.Id, proc.ProcessName + ".exe", path));
                }
                catch { }
            }
        }
        finally
        {
            foreach (var p in processes) p.Dispose();
        }
        return results;
    }

    public List<RunningProcessInfo> GetRunningProcesses(string? targetExe = null) => _processProvider(targetExe);

    public async Task<UpdateRecord> RunOfficialUpdateAsync(
        string? selectedPath = null,
        bool allowRunning = false,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        using var _ = new FileMutexLock(_store.Paths.UpdateLockFile, TimeSpan.Zero, "update_busy", "Another AGY update is already running.");
        var cliPath = selectedPath ?? _store.ReadSnapshot().Preferences.SelectedCliPath;
        var before = await _cli.ProbeAsync(cliPath, cancellationToken);
        var running = _processProvider(before.Path);
        if (running.Count > 0 && !allowRunning)
        {
            var busy = new UpdateRecord
            {
                Status = "busy",
                Path = before.Path,
                Before = before.Version,
                After = before.Version,
                RunningPids = running.Select(r => r.Pid).ToList(),
                Timestamp = DateTimeOffset.UtcNow.ToString("O"),
            };
            _store.Mutate(doc => doc.Preferences.LastUpdate = busy);
            return busy;
        }

        _logger.Info($"starting official update from {before.Version}");
        var psi = new ProcessStartInfo(before.Path)
        {
            WorkingDirectory = Path.GetDirectoryName(before.Path)!,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        psi.ArgumentList.Add("update");

        Process proc;
        try
        {
            proc = Process.Start(psi) ?? throw new IOException("Could not start agy.exe update.");
        }
        catch (Exception ex)
        {
            _logger.Error("agy update launch failed", ex);
            var failed = new UpdateRecord
            {
                Status = "failed",
                Path = before.Path,
                Before = before.Version,
                After = before.Version,
                Timestamp = DateTimeOffset.UtcNow.ToString("O"),
                Output = "Could not start agy.exe update.",
            };
            _store.Mutate(doc => doc.Preferences.LastUpdate = failed);
            return failed;
        }

        var timedOut = false;
        var cancelled = false;
        string outputText;
        int? exitCode;
        using (proc)
        {
            proc.StandardInput.Close();
            var outTask = proc.StandardOutput.ReadToEndAsync();
            var errTask = proc.StandardError.ReadToEndAsync();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(timeout ?? TimeSpan.FromMinutes(3));
            try
            {
                await proc.WaitForExitAsync(cts.Token);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                cancelled = true;
                try { proc.Kill(entireProcessTree: true); } catch { }
            }
            catch (OperationCanceledException)
            {
                timedOut = true;
                try { proc.Kill(entireProcessTree: true); } catch { }
            }
            var combined = (await outTask + "\n" + await errTask).Trim();
            outputText = combined.Length > 2000 ? combined[^2000..] : combined;
            exitCode = proc.HasExited ? proc.ExitCode : null;
        }

        string? afterVersion = null;
        try
        {
            afterVersion = (await _cli.ProbeAsync(before.Path, CancellationToken.None)).Version;
        }
        catch { afterVersion = null; }

        var status = cancelled ? "cancelled"
            : timedOut || afterVersion is null ? "unknown"
            : exitCode != 0 ? "failed"
            : afterVersion != before.Version ? "updated"
            : "unchanged";

        var rec = new UpdateRecord
        {
            Status = status,
            Path = before.Path,
            Before = before.Version,
            After = afterVersion,
            ExitCode = exitCode,
            Timestamp = DateTimeOffset.UtcNow.ToString("O"),
            Output = outputText,
        };
        _store.Mutate(doc => doc.Preferences.LastUpdate = rec);
        _logger.Info($"official update finished: status={status} before={before.Version} after={afterVersion} rc={exitCode}");
        return rec;
    }
}
