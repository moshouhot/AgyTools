using System.Diagnostics;
using System.Text;
using System.Text.Json;
using AgyTools.Core.Models;

namespace AgyTools.Core.Services;

public sealed class AppPaths
{
    public string RootDirectory { get; }
    public bool IsDefaultStoreDirectory { get; }
    public string LegacyPythonDirectory { get; }
    public string LegacyPythonDbFile => Path.Combine(LegacyPythonDirectory, "prototype.sqlite3");
    public string StateFile => Path.Combine(RootDirectory, "state.json");
    public string StateLockFile => Path.Combine(RootDirectory, "state.lock");
    public string LoginsDirectory => Path.Combine(RootDirectory, "logins");
    public string LoginsLockFile => Path.Combine(RootDirectory, "logins.lock");
    public string RecoveryDirectory => Path.Combine(RootDirectory, "recovery");
    public string LogsDirectory => Path.Combine(RootDirectory, "logs");
    public string TelegramDirectory => Path.Combine(RootDirectory, "telegram");
    public string BackupsDirectory { get; }
    public string WriterLockFile { get; }
    public string UpdateLockFile => Path.Combine(RootDirectory, "agytools-update.lock");

    public AppPaths(
        string? stateDirectory = null,
        string? backupsDirectory = null,
        string? legacyPythonDirectory = null,
        bool? isDefaultStoreDirectory = null)
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(localAppData))
            localAppData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "AppData", "Local");
        var defaultStore = Path.GetFullPath(Path.Combine(localAppData, "AgyTools", "store"));
        RootDirectory = Path.GetFullPath(stateDirectory ?? defaultStore);
        IsDefaultStoreDirectory = isDefaultStoreDirectory ??
                                  (string.IsNullOrWhiteSpace(stateDirectory) ||
                                   string.Equals(RootDirectory, defaultStore, StringComparison.OrdinalIgnoreCase));
        LegacyPythonDirectory = Path.GetFullPath(legacyPythonDirectory ?? Path.Combine(localAppData, "AgyTools", "live"));
        BackupsDirectory = Path.GetFullPath(backupsDirectory ?? Path.Combine(localAppData, "AgyTools", "backups"));
        WriterLockFile = Path.Combine(Path.GetDirectoryName(BackupsDirectory) ?? RootDirectory, "agytools-login-writer.lock");
    }

    public void EnsureDirectories()
    {
        Directory.CreateDirectory(RootDirectory);
        Directory.CreateDirectory(LoginsDirectory);
        Directory.CreateDirectory(RecoveryDirectory);
        Directory.CreateDirectory(LogsDirectory);
        Directory.CreateDirectory(TelegramDirectory);
    }
}

public static class AtomicFiles
{
    public static readonly JsonSerializerOptions JsonIndented = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
    };

    public static readonly JsonSerializerOptions JsonCompact = new()
    {
        WriteIndented = false,
        PropertyNameCaseInsensitive = true,
    };

    public static void WriteBytesAtomic(string path, ReadOnlySpan<byte> bytes)
    {
        var full = Path.GetFullPath(path);
        var dir = Path.GetDirectoryName(full)!;
        Directory.CreateDirectory(dir);
        var temp = Path.Combine(dir, $".{Path.GetFileName(full)}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temp, full, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp))
            {
                try { File.Delete(temp); } catch (IOException) { }
            }
        }
    }

    public static void WriteTextAtomic(string path, string content) =>
        WriteBytesAtomic(path, new UTF8Encoding(false).GetBytes(content));

    public static void WriteJsonAtomic<T>(string path, T value) =>
        WriteTextAtomic(path, JsonSerializer.Serialize(value, JsonIndented) + "\n");

    public static void WriteNewText(string path, string content)
    {
        var full = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        var bytes = new UTF8Encoding(false).GetBytes(content);
        try
        {
            using var stream = new FileStream(full, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            stream.Write(bytes);
            stream.Flush(flushToDisk: true);
        }
        catch (IOException) when (File.Exists(full))
        {
            throw new DomainException("export_exists", "Choose a new file; existing file was not overwritten.");
        }
    }
}

public sealed class FileMutexLock : IDisposable
{
    private readonly FileStream _stream;
    private bool _disposed;

    public FileMutexLock(string path, TimeSpan? timeout = null, string busyCode = "state_busy", string busyMessage = "Another AgyTools operation is in progress.")
    {
        var full = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        _stream = new FileStream(full, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite);
        var sw = Stopwatch.StartNew();
        var wait = timeout ?? TimeSpan.FromSeconds(5);
        try
        {
            while (true)
            {
                try
                {
                    _stream.Lock(0, 1);
                    break;
                }
                catch (IOException) when (wait > TimeSpan.Zero && sw.Elapsed < wait)
                {
                    Thread.Sleep(20);
                }
                catch (IOException)
                {
                    throw new DomainException(busyCode, busyMessage);
                }
            }
        }
        catch
        {
            _stream.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _stream.Unlock(0, 1); } catch (IOException) { }
        finally { _stream.Dispose(); }
    }
}
