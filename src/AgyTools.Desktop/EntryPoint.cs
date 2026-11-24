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

    private static bool IsCli(string[] args) => CliRunner.ShouldRouteToCli(args);

    private static void HideOwnConsole()
    {
        var window = GetConsoleWindow();
        if (window == IntPtr.Zero) return;
        var list = new uint[8];
        if (GetConsoleProcessList(list, (uint)list.Length) <= 1)
            ShowWindow(window, 0);
    }
}
