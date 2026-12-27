using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using SysinternalsHub.Services;
using WinRT.Interop;

namespace SysinternalsHub;

public partial class App : Application
{
    private const uint MB_OK = 0x00000000;
    private const uint MB_ICONERROR = 0x00000010;
    private const string CouldNotStartMessage = "SysHub could not start. Reinstall it if this keeps happening.";

    public static RunnerClient Runner { get; private set; } = null!;
    public static SettingsService Settings { get; private set; } = null!;
    public static SysinternalsDiscoveryService Discovery { get; private set; } = null!;
    public static ToolLauncherService Launcher { get; private set; } = null!;
    public static SysinternalsMonitorStore MonitorStore { get; private set; } = null!;
    public static ProcessInspectorService Inspector { get; private set; } = null!;
    public static MainWindow? MainWindowInstance { get; private set; }

    public App()
    {
        InitializeComponent();
        UnhandledException += OnUnhandledException;
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        var rawArgs = Environment.GetCommandLineArgs().Skip(1).ToArray();
        var cli = RunnerCommandLine.Parse(rawArgs);

        bool noActivate = cli.IsHeadlessDemo
            || string.Equals(Environment.GetEnvironmentVariable("SYSHUB_NO_ACTIVATE"), "1", StringComparison.Ordinal)
            || string.Equals(Environment.GetEnvironmentVariable("SYSHUB_HEADLESS_NO_ACTIVATE"), "1", StringComparison.Ordinal);

        if (string.IsNullOrWhiteSpace(cli.PipeName) && !cli.IsHeadlessDemo)
        {
            await TryRedirectToRunnerAndExitAsync(rawArgs, noActivate);
            return;
        }

        if (string.IsNullOrWhiteSpace(cli.PipeName) || cli.RunnerPid is null)
        {
            LogUiError("SysHub.UI.exe requires valid --pipe and --runner-pid arguments from SysHub.exe.");
            await ShowFatalErrorIfInteractiveAsync(CouldNotStartMessage, noActivate);
            Exit();
            return;
        }

        try
        {
            Runner = new RunnerClient(cli.PipeName, cli.RunnerPid.Value);
            InitializeAndSubscribeServices(DispatcherQueue.GetForCurrentThread());
            await Runner.ConnectAndHelloAsync();

            if (Runner.IsTerminated && string.Equals(Runner.TerminalReason, "app_quitting", StringComparison.Ordinal))
            {
                Exit();
                return;
            }

            MainWindowInstance = new MainWindow(
                headlessCaptureMode: cli.IsHeadlessDemo,
                noActivateMode: noActivate,
                initialTarget: cli.OpenTarget);
            Runner.SetDispatcher(MainWindowInstance.DispatcherQueue);

            int permanentLossHandled = 0;
            async void HandlePermanentConnectionLoss()
            {
                if (System.Threading.Interlocked.Exchange(ref permanentLossHandled, 1) != 0)
                {
                    return;
                }
                if (string.Equals(Runner.TerminalReason, "app_quitting", StringComparison.Ordinal))
                {
                    MainWindowInstance?.ForceCloseFromRunner();
                    return;
                }
                LogUiError($"Connection to SysHub Runner was lost permanently ({Runner.TerminalReason ?? "unknown"}).");
                await ShowFatalErrorIfInteractiveAsync(
                    "SysHub lost its connection and must close. Start SysHub again to continue.",
                    noActivate);
                MainWindowInstance?.ForceCloseFromRunner();
            }

            Runner.ConnectionLostPermanently += HandlePermanentConnectionLoss;
            if (Runner.IsTerminated)
            {
                HandlePermanentConnectionLoss();
                return;
            }

            MainWindowInstance.MaximizeIfSaved();
            if (noActivate)
            {
                MainWindowInstance.ShowHeadlessBehindWindows();
            }
            else
            {
                MainWindowInstance.Activate();
            }

            long hwnd = WindowNative.GetWindowHandle(MainWindowInstance).ToInt64();
            await Runner.SendUiReadyAsync(hwnd);

#if DEBUG || ENABLE_HEADLESS_CAPTURE
            if (cli.IsHeadlessDemo && !string.IsNullOrWhiteSpace(cli.HeadlessDemoMode) && !string.IsNullOrWhiteSpace(cli.HeadlessDemoOutPath))
            {
                _ = HeadlessDemoRecorder.RunAsync(MainWindowInstance, cli.HeadlessDemoMode, cli.HeadlessDemoOutPath);
            }
#endif
        }
        catch (Exception ex)
        {
            LogUiError($"Startup IPC handshake failed: {ex}");
            await ShowFatalErrorIfInteractiveAsync(
                "SysHub could not finish starting and must close. Start SysHub again.\n\nThe details are in %LOCALAPPDATA%\\SysHub\\ui-error.log.",
                noActivate);
            try { Runner?.Dispose(); } catch { }
            Exit();
        }
    }

    private static void InitializeAndSubscribeServices(DispatcherQueue? uiDispatcher)
    {
        if (uiDispatcher is not null)
        {
            Runner.SetDispatcher(uiDispatcher);
        }

        Settings = new SettingsService(Runner, initialSettings: null);
        Discovery = new SysinternalsDiscoveryService(Runner, Settings, initialCatalog: null, uiDispatcher);
        Launcher = new ToolLauncherService(Runner, initialAcquireActive: false);
        MonitorStore = new SysinternalsMonitorStore(Runner, initialHardware: null);
        Inspector = new ProcessInspectorService(Runner, MonitorStore);
    }

    private async Task TryRedirectToRunnerAndExitAsync(string[] forwardArgs, bool noActivate)
    {
        try
        {
            var runnerExe = Path.Combine(AppContext.BaseDirectory, "SysHub.exe");
            if (File.Exists(runnerExe))
            {
                var psi = new ProcessStartInfo
                {
                    FileName = runnerExe,
                    UseShellExecute = false
                };
                foreach (var a in forwardArgs)
                {
                    psi.ArgumentList.Add(a);
                }
                Process.Start(psi);
            }
            else
            {
                LogUiError($"SysHub.exe was not found next to SysHub.UI.exe ({runnerExe}).");
                await ShowFatalErrorIfInteractiveAsync("SysHub could not start because one of its files is missing. Reinstall SysHub.", noActivate);
            }
        }
        catch (Exception ex)
        {
            LogUiError($"Failed to redirect bare launch to SysHub.exe: {ex}");
            await ShowFatalErrorIfInteractiveAsync(CouldNotStartMessage, noActivate);
        }
        finally
        {
            Exit();
        }
    }

    private static async Task ShowFatalErrorIfInteractiveAsync(string message, bool noActivate)
    {
        if (noActivate) return;
        if (MainWindowInstance is { } window && await window.TryShowFatalErrorAsync(message)) return;
        try
        {
            IntPtr owner = MainWindowInstance is not null
                ? WindowNative.GetWindowHandle(MainWindowInstance)
                : IntPtr.Zero;
            MessageBoxW(owner, message, "SysHub", MB_OK | MB_ICONERROR);
        }
        catch { }
    }

    private void OnUnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs e)
    {
        LogUiError(e.Exception.ToString());
    }

    internal static void LogUiError(string context, Exception ex)
        => LogUiError($"{context}: {ex}");

    internal static void LogUiError(string message)
    {
        try
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(localAppData)) return;
            var logPath = Path.Combine(localAppData, "SysHub", "ui-error.log");
            LocalPathSafety.TryAppendTextLineSafe(
                logPath,
                $"[{DateTimeOffset.Now:O}] {message}\r\n",
                trustedRoot: localAppData);
        }
        catch { }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);
}
