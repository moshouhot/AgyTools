using System.Runtime.InteropServices;
using AgyTools.Cli;

namespace AgyTools.Desktop;

/// <summary>
/// Unified single-executable entry point (WinExe subsystem: zero console flash on double-click or startup).
/// English CLI subcommands and Stop Hooks dispatch directly to CliRunner without touching WPF or GUI single-instance locks,
/// using standard pipes/redirection when invoked by scripts/hooks or attaching to a parent console when available.
/// </summary>
internal static class EntryPoint
{
    private const uint AttachParentProcess = 0xFFFFFFFF;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AttachConsole(uint dwProcessId);

    [STAThread]
    public static int Main(string[] args)
    {
        if (IsCli(args))
        {
            if (!Console.IsOutputRedirected || !Console.IsErrorRedirected || !Console.IsInputRedirected)
                AttachConsole(AttachParentProcess);
            try
            {
                return CliRunner.RunAsync(args).GetAwaiter().GetResult();
            }
            finally
            {
                try { Console.Out.Flush(); } catch { }
                try { Console.Error.Flush(); } catch { }
            }
        }

        var app = new App();
        app.InitializeComponent();
        return app.Run();
    }

    private static bool IsCli(string[] args) => CliRunner.ShouldRouteToCli(args);
}
