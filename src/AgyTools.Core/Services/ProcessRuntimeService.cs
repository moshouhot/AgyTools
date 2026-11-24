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
    bool IsT3CodeManaged);

public sealed record RunningT3CodeInfo(
    int RootPid,
    string Name,
    string? ExecutablePath,
    DateTimeOffset? StartTime,
    IReadOnlyList<int> AllProcessIds);

public sealed record SwitchProcessSnapshot(
    IReadOnlyList<RunningAgyProcessInfo> AgyProcesses,
    IReadOnlyList<RunningT3CodeInfo> T3CodeInstances,
    IReadOnlyList<int> T3CodeRelatedPids)
{
    public static SwitchProcessSnapshot Empty { get; } = new([], [], []);

    public bool HasRunningAgy => AgyProcesses.Count > 0;
    public bool HasRunningT3Code => T3CodeInstances.Count > 0;

    public IReadOnlyList<string> RestartableT3CodePaths => T3CodeInstances
        .Select(t => t.ExecutablePath)
        .Where(p => !string.IsNullOrWhiteSpace(p))
        .Select(p => p!)
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToList();

    public bool CanRestartT3Code => RestartableT3CodePaths.Count > 0;
    public int StandaloneAgyCount => AgyProcesses.Count(p => !p.IsT3CodeManaged);
}

public sealed record T3CodeRestartResult(
    int KilledCount,
    IReadOnlyList<string> RelaunchedPaths,
    IReadOnlyList<string> Warnings);

/// <summary>
/// Inspects running agy.exe and T3 Code processes on Windows and supports
/// force-restarting T3 Code cleanly after switching the active AGY account.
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

    public static bool IsT3CodeProcessName(string? processName)
    {
        if (string.IsNullOrWhiteSpace(processName)) return false;
        var stem = Path.GetFileNameWithoutExtension(processName.Trim());
        if (stem.Equals("AgyTools", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("t3-resource-monitor", StringComparison.OrdinalIgnoreCase))
            return false;

        return stem.Equals("T3 Code", StringComparison.OrdinalIgnoreCase) ||
               stem.StartsWith("T3 Code (", StringComparison.OrdinalIgnoreCase) ||
               stem.Equals("t3code", StringComparison.OrdinalIgnoreCase) ||
               stem.Equals("t3-code", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsT3ResourceMonitorProcessName(string? processName)
    {
        if (string.IsNullOrWhiteSpace(processName)) return false;
        var stem = Path.GetFileNameWithoutExtension(processName.Trim());
        return stem.Equals("t3-resource-monitor", StringComparison.OrdinalIgnoreCase);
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

        int? FindRootT3Ancestor(int pid)
        {
            int? topT3 = null;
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
                if (IsT3CodeProcessName(parent.ProcessName))
                    topT3 = parent.Pid;
                currentPid = parent.Pid;
            }
            return topT3;
        }

        // Group T3 Code processes under their root T3 Code process.
        var t3All = processes.Where(p => p.Pid > 0 && IsT3CodeProcessName(p.ProcessName)).ToList();
        var t3Groups = new Dictionary<int, List<RawProcessEntry>>();
        foreach (var p in t3All)
        {
            var rootPid = FindRootT3Ancestor(p.Pid) ?? p.Pid;
            if (!t3Groups.TryGetValue(rootPid, out var group))
            {
                group = [];
                t3Groups[rootPid] = group;
            }
            group.Add(p);
        }

        var t3Instances = new List<RunningT3CodeInfo>(t3Groups.Count);
        foreach (var (rootPid, group) in t3Groups)
        {
            var root = byPid.TryGetValue(rootPid, out var r)
                ? r
                : group.OrderBy(g => g.StartTime ?? DateTimeOffset.MaxValue).ThenBy(g => g.Pid).First();
            var exePath = !string.IsNullOrWhiteSpace(root.ExecutablePath)
                ? root.ExecutablePath
                : group.Select(g => g.ExecutablePath).FirstOrDefault(path => !string.IsNullOrWhiteSpace(path));
            var displayName = Path.GetFileNameWithoutExtension(root.ProcessName.Trim());
            if (string.IsNullOrWhiteSpace(displayName)) displayName = "T3 Code";
            t3Instances.Add(new RunningT3CodeInfo(
                root.Pid,
                displayName,
                exePath,
                root.StartTime,
                group.Select(g => g.Pid).Distinct().OrderBy(id => id).ToList()));
        }
        t3Instances.Sort((a, b) =>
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
            var isT3Managed = FindRootT3Ancestor(p.Pid).HasValue || IsT3ManagedAgyPath(p.ExecutablePath);
            var exeName = p.ProcessName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                ? p.ProcessName
                : p.ProcessName + ".exe";
            agyList.Add(new RunningAgyProcessInfo(p.Pid, exeName, p.ExecutablePath, p.StartTime, isT3Managed));
        }
        agyList.Sort((a, b) =>
        {
            var cmp = (a.StartTime ?? DateTimeOffset.MaxValue).CompareTo(b.StartTime ?? DateTimeOffset.MaxValue);
            return cmp != 0 ? cmp : a.Pid.CompareTo(b.Pid);
        });

        // Collect all PIDs that belong to T3 Code so force-restart terminates only T3 Code + its helpers/ACP agy.exe.
        var relatedPids = new HashSet<int>();
        foreach (var p in t3All) relatedPids.Add(p.Pid);
        foreach (var agy in agyList.Where(a => a.IsT3CodeManaged)) relatedPids.Add(agy.Pid);
        foreach (var p in processes)
        {
            if (p.Pid > 0 && IsT3ResourceMonitorProcessName(p.ProcessName) && FindRootT3Ancestor(p.Pid).HasValue)
                relatedPids.Add(p.Pid);
        }
        if (excludeSelfPid.HasValue) relatedPids.Remove(excludeSelfPid.Value);

        return new SwitchProcessSnapshot(
            agyList,
            t3Instances,
            relatedPids.OrderBy(id => id).ToList());
    }

    public async Task<T3CodeRestartResult> ForceRestartT3CodeAsync(
        SwitchProcessSnapshot? initialSnapshot = null,
        CancellationToken cancellationToken = default)
    {
        var fresh = Inspect();
        var relaunchPaths = fresh.RestartableT3CodePaths
            .Concat(initialSnapshot?.RestartableT3CodePaths ?? [])
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (_checkExecutableExistsOnDisk)
            relaunchPaths = relaunchPaths.Where(File.Exists).ToList();

        if (relaunchPaths.Count == 0)
            throw new DomainException("t3_path_unavailable", "未找到可重启的 T3 Code 可执行文件路径，请手动重启 T3 Code。");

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
                    _logger?.Warn($"failed to terminate T3 Code related process {pid}: {ex.Message}");
                }
            }
        }

        KillBatch(fresh.T3CodeRelatedPids);

        // Wait up to 5 seconds for all T3 Code processes and T3-managed agy.exe processes to exit cleanly
        // so Electron releases its single-instance lock before relaunch.
        var stragglerSweeps = 0;
        for (var attempt = 0; attempt < 34; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var anyAlive = killedPids.Any(pid => _isProcessAlive(pid));
            if (!anyAlive)
            {
                var check = Inspect();
                if (check.T3CodeRelatedPids.Count == 0) break;
                if (stragglerSweeps < 3)
                {
                    stragglerSweeps++;
                    KillBatch(check.T3CodeRelatedPids);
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
                _logger?.Error($"failed to relaunch T3 Code at {exePath}", ex);
                throw new DomainException("t3_restart_failed", $"已结束 T3 Code，但重新启动失败：{ex.Message}", ex);
            }
        }

        _logger?.Info($"force-restarted T3 Code: killed={killedPids.Count} relaunched={relaunched.Count}");
        return new T3CodeRestartResult(killedPids.Count, relaunched, warnings);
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

        // Only open handles for interesting processes (agy, T3 Code, t3-resource-monitor) and their ancestors.
        var byPid = new Dictionary<int, (int ParentPid, string ExeFile)>(rawNodes.Count);
        foreach (var n in rawNodes)
        {
            if (n.Pid > 0) byPid[n.Pid] = (n.ParentPid, n.ExeFile);
        }

        var detailPids = new HashSet<int>();
        foreach (var n in rawNodes)
        {
            if (!IsAgyProcessName(n.ExeFile) &&
                !IsT3CodeProcessName(n.ExeFile) &&
                !IsT3ResourceMonitorProcessName(n.ExeFile))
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
