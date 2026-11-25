using System.Diagnostics;
using System.Runtime.InteropServices;
using AgyTools.Core.Models;

namespace AgyTools.Core.Services;

public sealed record RawProcessEntry(
    int Pid,
    int ParentPid,
    string ProcessName,
    string? ExecutablePath,
    DateTimeOffset? StartTime);

public sealed record RunningAgyProcessInfo(
    int Pid,
    string Name,
    string? ExecutablePath,
    DateTimeOffset? StartTime,
    bool IsAntigravityDesktopManaged,
    string SourceLabel);

public sealed record RunningAntigravityDesktopInfo(
    int RootPid,
    string Name,
    string? ExecutablePath,
    DateTimeOffset? StartTime,
    IReadOnlyList<int> AllProcessIds,
    IReadOnlyList<int> LanguageServerPids);

public sealed record SwitchProcessSnapshot(
    IReadOnlyList<RunningAgyProcessInfo> AgyProcesses,
    IReadOnlyList<RunningAntigravityDesktopInfo> AntigravityDesktopInstances,
    IReadOnlyList<int> AntigravityRelatedPids)
{
    public static SwitchProcessSnapshot Empty { get; } = new([], [], []);

    public bool HasRunningAgy => AgyProcesses.Count > 0;
    public bool HasRunningAntigravityDesktop => AntigravityDesktopInstances.Count > 0;
    public bool ShouldPromptBeforeSwitch => HasRunningAgy || HasRunningAntigravityDesktop;

    public IReadOnlyList<string> RestartableAntigravityPaths => AntigravityDesktopInstances
        .Select(t => t.ExecutablePath)
        .Where(p => !string.IsNullOrWhiteSpace(p))
        .Select(p => p!)
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToList();

    public bool CanRestartAntigravityDesktop => RestartableAntigravityPaths.Count > 0;
    public int StandaloneAgyCount => AgyProcesses.Count(p => !p.IsAntigravityDesktopManaged);
}

public sealed record AntigravityDesktopRestartResult(
    int KilledCount,
    IReadOnlyList<string> RelaunchedPaths,
    IReadOnlyList<string> Warnings);

/// <summary>
/// Inspects running agy.exe and Antigravity Desktop processes on Windows and supports
/// force-restarting Antigravity Desktop cleanly after switching the active AGY account.
/// </summary>
public sealed class ProcessRuntimeService
{
    private const uint Th32csSnapProcess = 0x00000002;
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private static readonly IntPtr InvalidHandleValue = new(-1);

    private readonly SafeLogger? _logger;
    private readonly Func<IReadOnlyList<RawProcessEntry>> _processEnumerator;
    private readonly Action<int> _killProcess;
    private readonly Func<int, bool> _isProcessAlive;
    private readonly Action<string> _launchExecutable;
    private readonly Func<TimeSpan, CancellationToken, Task> _delayAsync;
    private readonly int _selfPid;
    private readonly bool _checkExecutableExistsOnDisk;

    public ProcessRuntimeService(
        SafeLogger? logger = null,
        Func<IReadOnlyList<RawProcessEntry>>? processEnumerator = null,
        Action<int>? killProcess = null,
        Func<int, bool>? isProcessAlive = null,
        Action<string>? launchExecutable = null,
        Func<TimeSpan, CancellationToken, Task>? delayAsync = null,
        int? selfPid = null)
    {
        _logger = logger;
        _processEnumerator = processEnumerator ?? EnumerateWindowsProcesses;
        _killProcess = killProcess ?? DefaultKillProcess;
        _isProcessAlive = isProcessAlive ?? DefaultIsProcessAlive;
        _launchExecutable = launchExecutable ?? DefaultLaunchExecutable;
        _delayAsync = delayAsync ?? ((d, ct) => Task.Delay(d, ct));
        _selfPid = selfPid ?? Environment.ProcessId;
        _checkExecutableExistsOnDisk = launchExecutable is null;
    }

    public SwitchProcessSnapshot Inspect() =>
        Analyze(_processEnumerator(), excludeParentPid: _selfPid, excludeSelfPid: _selfPid);

    public static bool IsAgyProcessName(string? processName)
    {
        if (string.IsNullOrWhiteSpace(processName)) return false;
        var stem = Path.GetFileNameWithoutExtension(processName.Trim());
        return stem.Equals("agy", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsAntigravityDesktopProcessName(string? processName)
    {
        if (string.IsNullOrWhiteSpace(processName)) return false;
        var stem = Path.GetFileNameWithoutExtension(processName.Trim());
        if (stem.Equals("AgyTools", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("Uninstall Antigravity", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("antigravity_tools", StringComparison.OrdinalIgnoreCase))
            return false;

        return stem.Equals("Antigravity", StringComparison.OrdinalIgnoreCase) ||
               stem.StartsWith("Antigravity (", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsAntigravityLanguageServerProcessName(string? processName)
    {
        if (string.IsNullOrWhiteSpace(processName)) return false;
        var stem = Path.GetFileNameWithoutExtension(processName.Trim());
        return stem.Equals("language_server", StringComparison.OrdinalIgnoreCase) ||
               stem.StartsWith("language_server_", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsAntigravityLanguageServerPath(string? executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath)) return false;
        var normalized = executablePath.Replace('/', '\\');
        return normalized.Contains(@"\antigravity\", StringComparison.OrdinalIgnoreCase) &&
               IsAntigravityLanguageServerProcessName(Path.GetFileName(normalized));
    }

    public static bool IsT3CodeProcessName(string? processName)
    {
        if (string.IsNullOrWhiteSpace(processName)) return false;
        var stem = Path.GetFileNameWithoutExtension(processName.Trim());
        return stem.Equals("T3 Code", StringComparison.OrdinalIgnoreCase) ||
               stem.StartsWith("T3 Code (", StringComparison.OrdinalIgnoreCase) ||
               stem.Equals("t3code", StringComparison.OrdinalIgnoreCase) ||
               stem.Equals("t3-code", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsT3ManagedAgyPath(string? executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath)) return false;
        var normalized = executablePath.Replace('/', '\\');
        return normalized.Contains(@"\.t3\", StringComparison.OrdinalIgnoreCase) &&
               normalized.Contains("antigravity-acp", StringComparison.OrdinalIgnoreCase);
    }

    public static SwitchProcessSnapshot Analyze(
        IReadOnlyList<RawProcessEntry> processes,
        int? excludeParentPid = null,
        int? excludeSelfPid = null)
    {
        if (processes.Count == 0) return SwitchProcessSnapshot.Empty;

        var byPid = new Dictionary<int, RawProcessEntry>(processes.Count);
        foreach (var p in processes)
        {
            if (p.Pid > 0) byPid[p.Pid] = p;
        }

        int? FindTopMatchingAncestor(int pid, Func<RawProcessEntry, bool> predicate)
        {
            int? top = null;
            var currentPid = pid;
            var visited = new HashSet<int> { pid };
            for (var depth = 0; depth < 32; depth++)
            {
                if (!byPid.TryGetValue(currentPid, out var current)) break;
                if (current.ParentPid <= 0 || current.ParentPid == current.Pid) break;
                if (!visited.Add(current.ParentPid)) break;
                if (!byPid.TryGetValue(current.ParentPid, out var parent)) break;
                // Guard against Windows PID reuse: a parent cannot be started meaningfully after its child.
                if (parent.StartTime.HasValue && current.StartTime.HasValue &&
                    parent.StartTime.Value > current.StartTime.Value.AddSeconds(2))
                    break;
                if (predicate(parent))
                    top = parent.Pid;
                currentPid = parent.Pid;
            }
            return top;
        }

        // Group Antigravity Desktop Electron processes under their root Antigravity.exe process.
        var desktopAll = processes.Where(p => p.Pid > 0 && IsAntigravityDesktopProcessName(p.ProcessName)).ToList();
        var desktopGroups = new Dictionary<int, List<RawProcessEntry>>();
        foreach (var p in desktopAll)
        {
            var rootPid = FindTopMatchingAncestor(p.Pid, parent => IsAntigravityDesktopProcessName(parent.ProcessName)) ?? p.Pid;
            if (!desktopGroups.TryGetValue(rootPid, out var group))
            {
                group = [];
                desktopGroups[rootPid] = group;
            }
            group.Add(p);
        }

        // Identify language_server processes belonging to Antigravity Desktop.
        var langServerByRoot = new Dictionary<int, List<int>>();
        var orphanAntigravityLangServers = new List<int>();
        foreach (var p in processes)
        {
            if (p.Pid <= 0 || !IsAntigravityLanguageServerProcessName(p.ProcessName)) continue;
            var desktopRoot = FindTopMatchingAncestor(p.Pid, parent => IsAntigravityDesktopProcessName(parent.ProcessName));
            if (desktopRoot.HasValue)
            {
                if (!langServerByRoot.TryGetValue(desktopRoot.Value, out var list))
                {
                    list = [];
                    langServerByRoot[desktopRoot.Value] = list;
                }
                list.Add(p.Pid);
            }
            else if (IsAntigravityLanguageServerPath(p.ExecutablePath))
            {
                orphanAntigravityLangServers.Add(p.Pid);
            }
        }

        var desktopInstances = new List<RunningAntigravityDesktopInfo>(desktopGroups.Count);
        foreach (var (rootPid, group) in desktopGroups)
        {
            var root = byPid.TryGetValue(rootPid, out var r)
                ? r
                : group.OrderBy(g => g.StartTime ?? DateTimeOffset.MaxValue).ThenBy(g => g.Pid).First();
            var exePath = !string.IsNullOrWhiteSpace(root.ExecutablePath)
                ? root.ExecutablePath
                : group.Select(g => g.ExecutablePath).FirstOrDefault(path => !string.IsNullOrWhiteSpace(path));
            var stem = Path.GetFileNameWithoutExtension(root.ProcessName.Trim());
            var displayName = string.IsNullOrWhiteSpace(stem) || stem.Equals("Antigravity", StringComparison.OrdinalIgnoreCase)
                ? "Antigravity Desktop"
                : stem;
            var lsPids = langServerByRoot.TryGetValue(rootPid, out var ls)
                ? ls.Distinct().OrderBy(id => id).ToList()
                : [];
            desktopInstances.Add(new RunningAntigravityDesktopInfo(
                root.Pid,
                displayName,
                exePath,
                root.StartTime,
                group.Select(g => g.Pid).Distinct().OrderBy(id => id).ToList(),
                lsPids));
        }
        desktopInstances.Sort((a, b) =>
        {
            var cmp = (a.StartTime ?? DateTimeOffset.MaxValue).CompareTo(b.StartTime ?? DateTimeOffset.MaxValue);
            return cmp != 0 ? cmp : a.RootPid.CompareTo(b.RootPid);
        });

        // Identify running agy.exe processes (excluding AgyTools' own transient child if any).
        var agyList = new List<RunningAgyProcessInfo>();
        foreach (var p in processes)
        {
            if (p.Pid <= 0 || !IsAgyProcessName(p.ProcessName)) continue;
            if (excludeParentPid.HasValue && p.ParentPid == excludeParentPid.Value) continue;
            var isDesktopManaged = FindTopMatchingAncestor(p.Pid, parent => IsAntigravityDesktopProcessName(parent.ProcessName)).HasValue;
            var isT3Managed = !isDesktopManaged &&
                              (FindTopMatchingAncestor(p.Pid, parent => IsT3CodeProcessName(parent.ProcessName)).HasValue ||
                               IsT3ManagedAgyPath(p.ExecutablePath));
            var sourceLabel = isDesktopManaged
                ? "Antigravity Desktop"
                : isT3Managed
                    ? "T3 Code"
                    : "独立终端";
            var exeName = p.ProcessName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                ? p.ProcessName
                : p.ProcessName + ".exe";
            agyList.Add(new RunningAgyProcessInfo(p.Pid, exeName, p.ExecutablePath, p.StartTime, isDesktopManaged, sourceLabel));
        }
        agyList.Sort((a, b) =>
        {
            var cmp = (a.StartTime ?? DateTimeOffset.MaxValue).CompareTo(b.StartTime ?? DateTimeOffset.MaxValue);
            return cmp != 0 ? cmp : a.Pid.CompareTo(b.Pid);
        });

        // Collect all PIDs belonging to Antigravity Desktop so force-restart terminates only Antigravity Desktop
        // + its language_server + any agy.exe spawned by it (never T3 Code, standalone agy.exe, or AgyTools itself).
        var relatedPids = new HashSet<int>();
        foreach (var p in desktopAll) relatedPids.Add(p.Pid);
        foreach (var list in langServerByRoot.Values)
            foreach (var pid in list) relatedPids.Add(pid);
        foreach (var pid in orphanAntigravityLangServers) relatedPids.Add(pid);
        foreach (var agy in agyList.Where(a => a.IsAntigravityDesktopManaged)) relatedPids.Add(agy.Pid);
        if (excludeSelfPid.HasValue) relatedPids.Remove(excludeSelfPid.Value);

        return new SwitchProcessSnapshot(
            agyList,
            desktopInstances,
            relatedPids.OrderBy(id => id).ToList());
    }

    public async Task<AntigravityDesktopRestartResult> ForceRestartAntigravityDesktopAsync(
        SwitchProcessSnapshot? initialSnapshot = null,
        CancellationToken cancellationToken = default)
    {
        var fresh = Inspect();
        var relaunchPaths = fresh.RestartableAntigravityPaths
            .Concat(initialSnapshot?.RestartableAntigravityPaths ?? [])
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (_checkExecutableExistsOnDisk)
            relaunchPaths = relaunchPaths.Where(File.Exists).ToList();

        if (relaunchPaths.Count == 0)
            throw new DomainException("antigravity_path_unavailable", "未找到可重启的 Antigravity Desktop 可执行文件路径，请手动重启。");

        var warnings = new List<string>();
        var killedPids = new HashSet<int>();

        void KillBatch(IEnumerable<int> pids)
        {
            foreach (var pid in pids)
            {
                if (pid <= 0 || pid == _selfPid) continue;
                try
                {
                    _killProcess(pid);
                    killedPids.Add(pid);
                }
                catch (Exception ex)
                {
                    warnings.Add($"结束进程 PID {pid} 失败：{ex.Message}");
                    _logger?.Warn($"failed to terminate Antigravity Desktop related process {pid}: {ex.Message}");
                }
            }
        }

        KillBatch(fresh.AntigravityRelatedPids);

        // Wait up to 5 seconds for all Antigravity Desktop processes and language_server to exit cleanly
        // so Electron releases its single-instance lock before relaunch.
        var stragglerSweeps = 0;
        for (var attempt = 0; attempt < 34; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var anyAlive = killedPids.Any(pid => _isProcessAlive(pid));
            if (!anyAlive)
            {
                var check = Inspect();
                if (check.AntigravityRelatedPids.Count == 0) break;
                if (stragglerSweeps < 3)
                {
                    stragglerSweeps++;
                    KillBatch(check.AntigravityRelatedPids);
                }
            }
            await _delayAsync(TimeSpan.FromMilliseconds(150), cancellationToken);
        }

        // Brief settle period for Electron/Chromium single-instance pipe cleanup.
        await _delayAsync(TimeSpan.FromMilliseconds(400), cancellationToken);

        var relaunched = new List<string>();
        foreach (var exePath in relaunchPaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                _launchExecutable(exePath);
                relaunched.Add(exePath);
            }
            catch (Exception ex)
            {
                _logger?.Error($"failed to relaunch Antigravity Desktop at {exePath}", ex);
                throw new DomainException("antigravity_restart_failed", $"已结束 Antigravity Desktop，但重新启动失败：{ex.Message}", ex);
            }
        }

        _logger?.Info($"force-restarted Antigravity Desktop: killed={killedPids.Count} relaunched={relaunched.Count}");
        return new AntigravityDesktopRestartResult(killedPids.Count, relaunched, warnings);
    }

    private static void DefaultKillProcess(int pid)
    {
        try
        {
            using var proc = Process.GetProcessById(pid);
            if (!proc.HasExited)
                proc.Kill(entireProcessTree: false);
        }
        catch (ArgumentException) { } // Already exited.
        catch (InvalidOperationException) { } // Already exited.
    }

    private static bool DefaultIsProcessAlive(int pid)
    {
        try
        {
            using var proc = Process.GetProcessById(pid);
            return !proc.HasExited;
        }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
    }

    private static void DefaultLaunchExecutable(string exePath)
    {
        var psi = new ProcessStartInfo(exePath)
        {
            UseShellExecute = true,
            WorkingDirectory = Path.GetDirectoryName(exePath) ?? Environment.CurrentDirectory,
        };
        _ = Process.Start(psi) ?? throw new IOException($"Could not start {exePath}.");
    }

    public static IReadOnlyList<RawProcessEntry> EnumerateWindowsProcesses()
    {
        var snapshot = CreateToolhelp32Snapshot(Th32csSnapProcess, 0);
        if (snapshot == IntPtr.Zero || snapshot == InvalidHandleValue)
            return [];

        var rawNodes = new List<(int Pid, int ParentPid, string ExeFile)>();
        try
        {
            var entry = new ProcessEntry32W { dwSize = (uint)Marshal.SizeOf<ProcessEntry32W>() };
            if (Process32FirstW(snapshot, ref entry))
            {
                do
                {
                    rawNodes.Add(((int)entry.th32ProcessID, (int)entry.th32ParentProcessID, entry.szExeFile ?? ""));
                    entry.dwSize = (uint)Marshal.SizeOf<ProcessEntry32W>();
                }
                while (Process32NextW(snapshot, ref entry));
            }
        }
        finally
        {
            CloseHandle(snapshot);
        }

        // Only open handles for interesting processes (agy, Antigravity Desktop, language_server, T3 Code) and their ancestors.
        var byPid = new Dictionary<int, (int ParentPid, string ExeFile)>(rawNodes.Count);
        foreach (var n in rawNodes)
        {
            if (n.Pid > 0) byPid[n.Pid] = (n.ParentPid, n.ExeFile);
        }

        var detailPids = new HashSet<int>();
        foreach (var n in rawNodes)
        {
            if (!IsAgyProcessName(n.ExeFile) &&
                !IsAntigravityDesktopProcessName(n.ExeFile) &&
                !IsAntigravityLanguageServerProcessName(n.ExeFile) &&
                !IsT3CodeProcessName(n.ExeFile))
                continue;

            var curr = n.Pid;
            for (var depth = 0; depth < 32 && curr > 0; depth++)
            {
                if (!detailPids.Add(curr)) break;
                if (!byPid.TryGetValue(curr, out var info)) break;
                if (info.ParentPid <= 0 || info.ParentPid == curr) break;
                curr = info.ParentPid;
            }
        }

        var results = new List<RawProcessEntry>(rawNodes.Count);
        foreach (var n in rawNodes)
        {
            string? fullPath = null;
            DateTimeOffset? startTime = null;
            if (detailPids.Contains(n.Pid))
                (fullPath, startTime) = QueryProcessDetails(n.Pid);

            results.Add(new RawProcessEntry(n.Pid, n.ParentPid, n.ExeFile, fullPath, startTime));
        }
        return results;
    }

    private static (string? ExecutablePath, DateTimeOffset? StartTime) QueryProcessDetails(int pid)
    {
        var handle = OpenProcess(ProcessQueryLimitedInformation, false, (uint)pid);
        if (handle == IntPtr.Zero) return (null, null);
        try
        {
            string? exePath = null;
            var buffer = new char[1024];
            var size = (uint)buffer.Length;
            if (QueryFullProcessImageNameW(handle, 0, buffer, ref size) && size > 0)
                exePath = new string(buffer, 0, (int)size);

            DateTimeOffset? startTime = null;
            if (GetProcessTimes(handle, out var creation, out _, out _, out _))
            {
                var ft = creation.ToInt64();
                if (ft > 0)
                {
                    try { startTime = DateTimeOffset.FromFileTime(ft).ToLocalTime(); }
                    catch { }
                }
            }
            return (exePath, startTime);
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry32W
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ProcessID;
        public IntPtr th32DefaultHeapID;
        public uint th32ModuleID;
        public uint cntThreads;
        public uint th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szExeFile;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileTime
    {
        public uint LowDateTime;
        public uint HighDateTime;
        public long ToInt64() => ((long)HighDateTime << 32) | LowDateTime;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

    [DllImport("kernel32.dll", EntryPoint = "Process32FirstW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32FirstW(IntPtr hSnapshot, ref ProcessEntry32W lppe);

    [DllImport("kernel32.dll", EntryPoint = "Process32NextW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32NextW(IntPtr hSnapshot, ref ProcessEntry32W lppe);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageNameW(IntPtr hProcess, uint dwFlags, [Out] char[] lpExeName, ref uint lpdwSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessTimes(IntPtr hProcess, out FileTime lpCreationTime, out FileTime lpExitTime, out FileTime lpKernelTime, out FileTime lpUserTime);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);
}
