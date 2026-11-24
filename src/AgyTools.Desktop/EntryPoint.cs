using System.Runtime.InteropServices;
using AgyTools.Cli;

namespace AgyTools.Desktop;

/// <summary>
/// Unified single-executable entry point (modeled on CodexTools.Desktop.EntryPoint).
/// English CLI subcommands dispatch directly to CliRunner without touching WPF or GUI single-instance locks.
/// Launching without CLI subcommands hides any OS-allocated console and starts the WPF shell.
/// </summary>
internal static class EntryPoint
{
    private static readonly string[] GuiFlags = ["--tray", "--background", "--smoke"];

    [DllImport("kernel32.dll")] private static extern IntPtr GetConsoleWindow();
    [DllImport("kernel32.dll")] private static extern uint GetConsoleProcessList(uint[] list, uint count);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [STAThread]
    public static int Main(string[] args)
    {
        if (IsCli(args))
            return CliRunner.RunAsync(args).GetAwaiter().GetResult();

        HideOwnConsole();
        var app = new App();
        app.InitializeComponent();
        return app.Run();
    }

    private static bool IsCli(string[] args)
    {
        if (args.Length == 0) return false;
        // Validate --state-dir before checking GUI flags so "--state-dir --tray" or "--state-dir --version"
        // routes to CliRunner and fails with exit code 2 instead of swallowing the flag as a path.
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--state-dir")
            {
                if (i + 1 >= args.Length || string.IsNullOrWhiteSpace(args[i + 1]) || args[i + 1].StartsWith('-'))
                    return true;
                i++;
            }
        }
        if (args.Contains("--help", StringComparer.Ordinal) || args.Contains("-h", StringComparer.Ordinal) || args.Contains("--version", StringComparer.Ordinal))
            return true;
        foreach (var flag in GuiFlags)
            if (args.Contains(flag, StringComparer.Ordinal)) return false;
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--state-dir") { i++; continue; }
            if (args[i] == "--live") continue;
            // Any other positional command or unknown flag routes to CLI so typos exit 2 cleanly instead of opening GUI.
            return true;
        }
        return false;
    }

    private static void HideOwnConsole()
    {
        var window = GetConsoleWindow();
        if (window == IntPtr.Zero) return;
        var list = new uint[8];
        if (GetConsoleProcessList(list, (uint)list.Length) <= 1)
            ShowWindow(window, 0);
    }
}
