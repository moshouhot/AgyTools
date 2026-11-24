using System.Security.Cryptography;
using System.Text;
using System.Windows.Threading;

namespace AgyTools.Desktop;

public sealed class HostSingleInstance : IDisposable
{
    private readonly Mutex _mutex;
    private readonly EventWaitHandle _show;
    private readonly CancellationTokenSource _closing = new();
    private Task? _listener;
    public bool IsPrimary { get; }

    public HostSingleInstance(string stateDirectory)
    {
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(stateDirectory).ToLowerInvariant())))[..16];
        _mutex = new Mutex(true, @"Local\AgyTools-Desktop-" + key, out var primary);
        IsPrimary = primary;
        _show = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\AgyTools-Show-" + key);
    }

    public void Signal() => _show.Set();

    public void Listen(Dispatcher dispatcher, Action callback)
    {
        _listener = Task.Run(() =>
        {
            while (WaitHandle.WaitAny([_show, _closing.Token.WaitHandle]) == 0)
            {
                if (!dispatcher.HasShutdownStarted)
                    dispatcher.BeginInvoke(callback);
            }
        });
    }

    public void Dispose()
    {
        _closing.Cancel();
        if (_listener is null) { _show.Dispose(); _closing.Dispose(); }
        else _ = _listener.ContinueWith(_ => { _show.Dispose(); _closing.Dispose(); }, TaskScheduler.Default);
        if (IsPrimary)
        {
            try { _mutex.ReleaseMutex(); } catch (ApplicationException) { }
        }
        _mutex.Dispose();
    }
}
