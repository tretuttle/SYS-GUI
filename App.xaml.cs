using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using SysinternalsHub.Services;
using WinRT.Interop;

namespace SysinternalsHub;

public partial class App : Application
{
    private const uint MB_OK = 0x00000000;
    private const uint MB_ICONERROR = 0x00000010;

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
            TryRedirectToRunnerAndExit(rawArgs, noActivate);
            return;
        }

        if (string.IsNullOrWhiteSpace(cli.PipeName) || cli.RunnerPid is null)
        {
            const string msg = "SysHub.UI.exe requires valid --pipe and --runner-pid arguments from SysHub.exe.";
            LogUiError(msg);
            ShowFatalDialogIfInteractive(msg, noActivate);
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
            void HandlePermanentConnectionLoss()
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
                ShowFatalDialogIfInteractive(
                    "SysHub lost its connection to the SysHub background service and must close.",
                    noActivate);
                MainWindowInstance?.ForceCloseFromRunner();
            }

            Runner.ConnectionLostPermanently += HandlePermanentConnectionLoss;
            if (Runner.IsTerminated)
            {
                HandlePermanentConnectionLoss();
                return;
            }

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
            ShowFatalDialogIfInteractive(
                $"SysHub could not connect to its background service:\n\n{ex.Message}",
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

    private void TryRedirectToRunnerAndExit(string[] forwardArgs, bool noActivate)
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
                string msg = $"SysHub.exe was not found next to SysHub.UI.exe ({runnerExe}).";
                LogUiError(msg);
                ShowFatalDialogIfInteractive(msg, noActivate);
            }
        }
        catch (Exception ex)
        {
            LogUiError($"Failed to redirect bare launch to SysHub.exe: {ex}");
            ShowFatalDialogIfInteractive($"Failed to launch SysHub.exe:\n\n{ex.Message}", noActivate);
        }
        finally
        {
            Exit();
        }
    }

    private static void ShowFatalDialogIfInteractive(string message, bool noActivate)
    {
        if (noActivate) return;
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
