#if DEBUG || ENABLE_HEADLESS_CAPTURE
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Graphics.Canvas;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using SysinternalsHub.Views;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Storage.Streams;
using WinRT.Interop;

namespace SysinternalsHub.Services;

/// <summary>
/// Captures the background SysHub window via Windows.Graphics.Capture + Win2D (+ optional ffmpeg)
/// without ever activating the window or touching mouse/keyboard input.
/// Excluded from default Release builds unless ENABLE_HEADLESS_CAPTURE is defined.
/// </summary>
internal static class HeadlessDemoRecorder
{
    public static async Task RunAsync(MainWindow window, string mode, string outputPath)
    {
        bool isPhase2Stills = mode.Equals("phase2-stills", StringComparison.OrdinalIgnoreCase);
        bool isWaves23Stills = mode.Equals("waves23-stills", StringComparison.OrdinalIgnoreCase);
        bool stillsMode = isPhase2Stills || isWaves23Stills;
        var logPath = stillsMode
            ? Path.Combine(outputPath, "capture.log")
            : Path.ChangeExtension(outputPath, ".log");

        void Log(string msg)
        {
            try { File.AppendAllText(logPath, $"[{DateTimeOffset.Now:HH:mm:ss.fff}] {msg}\r\n"); } catch { }
        }

        try
        {
            if (stillsMode)
            {
                Directory.CreateDirectory(outputPath);
            }
            else
            {
                Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
            }
            if (File.Exists(logPath)) File.Delete(logPath);
            Log($"Starting headless capture mode={mode} -> {outputPath}");

            // Pre-navigate inline-cli to ClockRes before capture starts so clip opens directly on ClockRes
            if (mode.Equals("inline-cli", StringComparison.OrdinalIgnoreCase))
            {
                await RunOnUiAsync(window.DispatcherQueue, () =>
                {
                    var clockres = App.Discovery.FindTool("Clockres");
                    if (clockres is not null) window.NavigateToTool(clockres);
                });
            }

            // Let initial XAML layout + Lottie settle before first captured frame
            await Task.Delay(1200);

            if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 20348))
            {
                Log("ERROR: Headless GraphicsCapture requires Windows 11 (build 20348+).");
                return;
            }

            var hwnd = WindowNative.GetWindowHandle(window);
            var winId = new Windows.UI.WindowId { Value = (ulong)hwnd.ToInt64() };
            var captureItem = GraphicsCaptureItem.TryCreateFromWindowId(winId);
            if (captureItem is null)
            {
                Log("ERROR: GraphicsCaptureItem.TryCreateFromWindowId returned null.");
                return;
            }

            int width = captureItem.Size.Width;
            int height = captureItem.Size.Height;
            Log($"CaptureItem size: {width}x{height}");

            using var canvasDevice = CanvasDevice.GetSharedDevice();
            using var framePool = Direct3D11CaptureFramePool.CreateFreeThreaded(
                canvasDevice,
                DirectXPixelFormat.B8G8R8A8UIntNormalized,
                2,
                captureItem.Size);
            using var session = framePool.CreateCaptureSession(captureItem);
            session.IsCursorCaptureEnabled = false;

            byte[]? latestFrame = null;
            int frameBytesExpected = width * height * 4;
            int framesArrived = 0;

            framePool.FrameArrived += (pool, _) =>
            {
                using var frame = pool.TryGetNextFrame();
                if (frame is null) return;
                try
                {
                    if (frame.ContentSize.Width != width || frame.ContentSize.Height != height) return;
                    using var bitmap = CanvasBitmap.CreateFromDirect3D11Surface(canvasDevice, frame.Surface);
                    var bytes = bitmap.GetPixelBytes();
                    if (bytes.Length == frameBytesExpected)
                    {
                        Volatile.Write(ref latestFrame, bytes);
                        Interlocked.Increment(ref framesArrived);
                    }
                }
                catch { }
            };

            session.StartCapture();

            // Wait up to 3s for first frame from DWM
            for (int i = 0; i < 60 && Volatile.Read(ref latestFrame) is null; i++)
            {
                await Task.Delay(50);
            }

            if (Volatile.Read(ref latestFrame) is null)
            {
                Log("ERROR: No frames received from DWM.");
                return;
            }
            Log($"First frame received (arrived={framesArrived}).");

            if (stillsMode)
            {
                async Task SavePngAsync(string fileName)
                {
                    await Task.Delay(350);
                    var bytes = Volatile.Read(ref latestFrame);
                    if (bytes is null) return;
                    using var bmp = CanvasBitmap.CreateFromBytes(
                        canvasDevice,
                        bytes,
                        width,
                        height,
                        DirectXPixelFormat.B8G8R8A8UIntNormalized);
                    var fullPath = Path.Combine(outputPath, fileName);
                    using var fs = new FileStream(fullPath, FileMode.Create, FileAccess.Write, FileShare.None);
                    using var ras = fs.AsRandomAccessStream();
                    await bmp.SaveAsync(ras, CanvasBitmapFileFormat.Png);
                    Log($"Saved PNG: {fullPath} ({width}x{height})");
                }

                if (isWaves23Stills)
                {
                    await RunWaves23StillsChoreographyAsync(window, outputPath, SavePngAsync, Log);
                }
                else
                {
                    await RunPhase2StillsChoreographyAsync(window, outputPath, SavePngAsync, Log);
                }
                return;
            }

            Log("Launching ffmpeg...");
            const int fps = 24;
            var ffmpeg = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = "ffmpeg",
                    Arguments = $"-y -f rawvideo -pix_fmt bgra -s {width}x{height} -r {fps} -i pipe:0 -vf \"scale=trunc(iw/2)*2:trunc(ih/2)*2\" -c:v libx264 -preset fast -crf 17 -pix_fmt yuv420p \"{outputPath}\"",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardInput = true,
                    RedirectStandardError = true
                }
            };
            ffmpeg.Start();
            var stderrTask = ffmpeg.StandardError.ReadToEndAsync();

            using var pumpCts = new CancellationTokenSource();
            int writtenFrames = 0;
            var pumpTask = Task.Run(async () =>
            {
                var sw = Stopwatch.StartNew();
                var stdin = ffmpeg.StandardInput.BaseStream;
                while (!pumpCts.IsCancellationRequested)
                {
                    var buf = Volatile.Read(ref latestFrame);
                    if (buf is not null)
                    {
                        await stdin.WriteAsync(buf, 0, buf.Length, CancellationToken.None);
                        writtenFrames++;
                    }
                    long nextMs = (writtenFrames * 1000L) / fps;
                    int waitMs = (int)(nextMs - sw.ElapsedMilliseconds);
                    if (waitMs > 1)
                    {
                        try { await Task.Delay(waitMs, pumpCts.Token); } catch (OperationCanceledException) { break; }
                    }
                }
                await stdin.FlushAsync();
                stdin.Close();
            });

            if (mode.Equals("dashboard-tour", StringComparison.OrdinalIgnoreCase))
            {
                await RunDashboardTourChoreographyAsync(window, Log);
            }
            else if (mode.Equals("inline-cli", StringComparison.OrdinalIgnoreCase))
            {
                await RunInlineCliChoreographyAsync(window, Log);
            }
            else if (mode.Equals("experimental", StringComparison.OrdinalIgnoreCase))
            {
                await RunExperimentalShowcaseAsync(window, Log);
            }

            pumpCts.Cancel();
            await pumpTask;
            await ffmpeg.WaitForExitAsync();
            var stderr = await stderrTask;
            Log($"ffmpeg exit={ffmpeg.ExitCode}, framesArrived={framesArrived}, writtenFrames={writtenFrames}");
            if (ffmpeg.ExitCode != 0)
            {
                Log($"ffmpeg stderr:\r\n{stderr}");
            }
        }
        catch (Exception ex)
        {
            Log($"EXCEPTION: {ex}");
        }
        finally
        {
            try { await App.Runner.QuitAppAsync(); } catch { }
            window.DispatcherQueue.TryEnqueue(window.ForceCloseFromRunner);
        }
    }

    private static async Task RunWaves23StillsChoreographyAsync(
        MainWindow window,
        string outputDir,
        Func<string, Task> savePngAsync,
        Action<string> log)
    {
        var dq = window.DispatcherQueue;

        // 1. Home Dark
        log("Capture 01: Home (Dark)");
        await RunOnUiAsync(dq, () => window.SetThemeForHeadlessCapture(ElementTheme.Dark));
        await Task.Delay(700);
        await savePngAsync("01_home_dark.png");

        // 2. Home Light (verifies Quick Commands theme brushes and card contrast)
        log("Capture 02: Home (Light)");
        await RunOnUiAsync(dq, () => window.SetThemeForHeadlessCapture(ElementTheme.Light));
        await Task.Delay(700);
        await savePngAsync("02_home_light.png");

        // Switch back to Dark for All Tools
        await RunOnUiAsync(dq, () =>
        {
            window.SetThemeForHeadlessCapture(ElementTheme.Dark);
            window.NavigateToTag("all");
        });
        await Task.Delay(600);

        // 3. All Tools Cards (Dark)
        log("Capture 03: All Tools Cards (Dark)");
        await RunOnUiAsync(dq, () =>
        {
            if (window.MainContentFrame.Content is AllToolsPage allPage)
            {
                allPage.SetViewMode("cards", groupByCategory: false);
            }
        });
        await Task.Delay(600);
        await savePngAsync("03_all_tools_grid_dark.png");

        // 4. All Tools TableView with Pin column (Dark)
        log("Capture 04: All Tools TableView (Dark)");
        await RunOnUiAsync(dq, () =>
        {
            if (window.MainContentFrame.Content is AllToolsPage allPage)
            {
                allPage.SetViewMode("table", groupByCategory: false);
            }
        });
        await Task.Delay(700);
        await savePngAsync("04_all_tools_table_dark.png");

        // 5. Tool Detail -> PsInfo inline execution (stretched layout + real output)
        log("Capture 05: Tool Detail PsInfo (Dark)");
        await RunOnUiAsync(dq, () =>
        {
            var psinfo = App.Discovery.FindTool("PsInfo");
            if (psinfo is not null)
            {
                window.NavigateToTool(psinfo, autoRunArguments: "-nobanner");
            }
        });
        await Task.Delay(4000);
        await savePngAsync("05_tool_detail_psinfo_dark.png");

        // 6. Live Monitor -> Processes (Dark)
        log("Capture 06: Live Monitor Processes (Dark)");
        await RunOnUiAsync(dq, () => window.NavigateToTag("monitor"));
        var procDeadline = DateTime.UtcNow.AddSeconds(12);
        while (DateTime.UtcNow < procDeadline)
        {
            bool ready = false;
            await RunOnUiAsync(dq, () =>
            {
                ready = App.MonitorStore.Processes.Count > 20 &&
                        App.MonitorStore.TimeLabels.Count >= 2 &&
                        App.MonitorStore.PhysicalMemoryGb is > 0;
            });
            if (ready) break;
            await Task.Delay(300);
        }
        await Task.Delay(800);
        await savePngAsync("06_monitor_processes_dark.png");

        // 7. Live Monitor -> Processes (Light - verifies chart Light contrast)
        log("Capture 07: Live Monitor Processes (Light)");
        await RunOnUiAsync(dq, () => window.SetThemeForHeadlessCapture(ElementTheme.Light));
        await Task.Delay(700);
        await savePngAsync("07_monitor_processes_light.png");

        // 8. Live Monitor -> Process Tree (Dark)
        log("Capture 08: Live Monitor Process Tree (Dark)");
        await RunOnUiAsync(dq, async () =>
        {
            window.SetThemeForHeadlessCapture(ElementTheme.Dark);
            if (window.MainContentFrame.Content is LiveMonitorPage mon)
            {
                await mon.SwitchToSectionAsync("processes", enableTree: true);
            }
        });
        await Task.Delay(900);
        await savePngAsync("08_monitor_tree_dark.png");

        // 9. Live Monitor -> Connections (Dark)
        log("Capture 09: Live Monitor Connections (Dark)");
        await RunOnUiAsync(dq, async () =>
        {
            if (window.MainContentFrame.Content is LiveMonitorPage mon)
            {
                await mon.SwitchToSectionAsync("connections", groupState: false);
            }
        });
        var connDeadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < connDeadline)
        {
            bool ready = false;
            await RunOnUiAsync(dq, () => { ready = App.MonitorStore.Connections.Count > 5; });
            if (ready) break;
            await Task.Delay(300);
        }
        await Task.Delay(700);
        await savePngAsync("09_monitor_connections_dark.png");

        // 10. Live Monitor -> Scratchpad (Dark)
        log("Capture 10: Live Monitor Scratchpad (Dark)");
        await RunOnUiAsync(dq, async () =>
        {
            if (window.MainContentFrame.Content is LiveMonitorPage mon)
            {
                await mon.SwitchToScratchpadAsync();
            }
        });
        await Task.Delay(600);
        await savePngAsync("10_monitor_scratchpad_dark.png");

        // 11. Settings (Dark)
        log("Capture 11: Settings (Dark)");
        await RunOnUiAsync(dq, () => window.NavigateToTag("settings"));
        await Task.Delay(700);
        await savePngAsync("11_settings_dark.png");

        // 12. Settings (Light)
        log("Capture 12: Settings (Light)");
        await RunOnUiAsync(dq, () => window.SetThemeForHeadlessCapture(ElementTheme.Light));
        await Task.Delay(700);
        await savePngAsync("12_settings_light.png");

        log($"Completed all 12 Waves 2-3 stills in {outputDir}");
    }

    private static async Task RunPhase2StillsChoreographyAsync(
        MainWindow window,
        string outputDir,
        Func<string, Task> savePngAsync,
        Action<string> log)
    {
        var dq = window.DispatcherQueue;

        // 1. Home dashboard
        log("Capture 1: Home");
        await Task.Delay(700);
        await savePngAsync("01_home.png");

        // 2. Live Monitor -> Processes (wait for real psinfo + 2 pslist samples so real charts populate)
        log("Capture 2: Live Monitor (Processes)");
        await RunOnUiAsync(dq, () => window.NavigateToTag("monitor"));
        var procDeadline = DateTime.UtcNow.AddSeconds(12);
        while (DateTime.UtcNow < procDeadline)
        {
            bool ready = false;
            await RunOnUiAsync(dq, () =>
            {
                ready = App.MonitorStore.Processes.Count > 20 &&
                        App.MonitorStore.TimeLabels.Count >= 2 &&
                        App.MonitorStore.PhysicalMemoryGb is > 0;
            });
            if (ready) break;
            await Task.Delay(300);
        }
        await Task.Delay(800);
        await savePngAsync("02_monitor_processes.png");

        // 3. Live Monitor -> Process Tree
        log("Capture 3: Live Monitor (Process Tree)");
        await RunOnUiAsync(dq, async () =>
        {
            if (window.MainContentFrame.Content is LiveMonitorPage mon)
            {
                await mon.SwitchToSectionAsync("processes", enableTree: true);
            }
        });
        await Task.Delay(900);
        await savePngAsync("03_monitor_tree.png");

        // 4. Live Monitor -> Connections (wait for real tcpvcon IPv6 + Count rows)
        log("Capture 4: Live Monitor (Connections with IPv6 & Count)");
        await RunOnUiAsync(dq, async () =>
        {
            if (window.MainContentFrame.Content is LiveMonitorPage mon)
            {
                await mon.SwitchToSectionAsync("connections", groupState: false);
            }
        });
        var connDeadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < connDeadline)
        {
            bool ready = false;
            await RunOnUiAsync(dq, () =>
            {
                ready = App.MonitorStore.Connections.Count > 5;
            });
            if (ready) break;
            await Task.Delay(300);
        }
        await Task.Delay(800);
        await savePngAsync("04_monitor_connections.png");

        // 4b. Live Monitor -> Connections filtered to IPv6 (TCPV6/UDPV6 + Count)
        log("Capture 4b: Live Monitor (Connections IPv6 filter)");
        await RunOnUiAsync(dq, () =>
        {
            if (window.MainContentFrame.Content is LiveMonitorPage mon)
            {
                mon.SetConnectionFilterForDemo("V6");
            }
        });
        await Task.Delay(500);
        await savePngAsync("04b_monitor_connections_ipv6.png");
        await RunOnUiAsync(dq, () =>
        {
            if (window.MainContentFrame.Content is LiveMonitorPage mon)
            {
                mon.SetConnectionFilterForDemo(string.Empty);
            }
        });

        // 4c. Live Monitor -> Scratchpad (InkCanvas + InkToolbar experimental control)
        log("Capture 4c: Live Monitor (Scratchpad InkCanvas)");
        await RunOnUiAsync(dq, async () =>
        {
            if (window.MainContentFrame.Content is LiveMonitorPage mon)
            {
                await mon.SwitchToScratchpadAsync();
            }
        });
        await Task.Delay(700);
        await savePngAsync("04c_monitor_scratchpad.png");

        // 5. All Tools (TableView grouped by category)
        log("Capture 5: All Tools (TableView grouped)");
        await RunOnUiAsync(dq, () => window.NavigateToTag("all"));
        await Task.Delay(500);
        await RunOnUiAsync(dq, () =>
        {
            if (window.MainContentFrame.Content is AllToolsPage allPage)
            {
                allPage.SetViewMode("table", groupByCategory: true);
            }
        });
        await Task.Delay(800);
        await savePngAsync("05_all_tools.png");

        // 6. Tool Detail -> PsInfo inline UTF-16LE execution through Rust Runner
        log("Capture 6: Tool Detail (PsInfo UTF-16LE inline output)");
        await RunOnUiAsync(dq, () =>
        {
            var psinfo = App.Discovery.FindTool("PsInfo");
            if (psinfo is not null)
            {
                window.NavigateToTool(psinfo, autoRunArguments: "-nobanner");
            }
        });
        await Task.Delay(4500);
        await savePngAsync("06_tool_detail_psinfo.png");

        log($"Completed all Phase 2 stills in {outputDir}");
    }

    private static Task RunOnUiAsync(DispatcherQueue dq, Action action)
    {
        var tcs = new TaskCompletionSource();
        dq.TryEnqueue(() =>
        {
            try { action(); tcs.SetResult(); }
            catch (Exception ex) { tcs.SetException(ex); }
        });
        return tcs.Task;
    }

    private static Task RunOnUiAsync(DispatcherQueue dq, Func<Task> asyncAction)
    {
        var tcs = new TaskCompletionSource();
        dq.TryEnqueue(async () =>
        {
            try { await asyncAction(); tcs.SetResult(); }
            catch (Exception ex) { tcs.SetException(ex); }
        });
        return tcs.Task;
    }

    private static async Task RunDashboardTourChoreographyAsync(MainWindow window, Action<string> log)
    {
        var dq = window.DispatcherQueue;

        log("Step 1: Home dashboard hold");
        await Task.Delay(2100);

        log("Step 2: Navigate to Welcome Tour (Warp intro)");
        await RunOnUiAsync(dq, () => window.NavigateToTag("tour"));
        await Task.Delay(1550);

        log("Step 3: Smooth parallax pointer sweep across wall-to-wall canopy");
        (double nx, double ny, int steps)[] waypoints =
        {
            (-0.78, -0.35, 24),
            (-0.22, -0.18, 22),
            ( 0.24, -0.38, 24),
            ( 0.80, -0.22, 24),
            ( 0.16,  0.14, 22),
            (-0.22,  0.14, 22),
            ( 0.00, -0.20, 18),
        };

        double prevX = -0.75, prevY = -0.15;
        foreach (var (tx, ty, steps) in waypoints)
        {
            for (int s = 1; s <= steps; s++)
            {
                double t = s / (double)steps;
                double ease = t * t * (3.0 - 2.0 * t);
                double cx = prevX + (tx - prevX) * ease;
                double cy = prevY + (ty - prevY) * ease;
                await RunOnUiAsync(dq, () =>
                {
                    if (window.MainContentFrame.Content is WelcomeTourPage tour)
                    {
                        tour.SetSimulatedPointer(cx, cy, inside: true);
                    }
                });
                await Task.Delay(26);
            }
            prevX = tx;
            prevY = ty;
            await Task.Delay(180);
        }

        await RunOnUiAsync(dq, () =>
        {
            if (window.MainContentFrame.Content is WelcomeTourPage tour)
            {
                tour.SetSimulatedPointer(0, 0, inside: false);
            }
        });
        await Task.Delay(320);

        log("Step 4: Open Process Explorer showcase");
        await RunOnUiAsync(dq, () =>
        {
            if (window.MainContentFrame.Content is WelcomeTourPage tour)
            {
                tour.SelectToolById("procexp");
            }
        });
        await Task.Delay(2100);
    }

    private static async Task RunInlineCliChoreographyAsync(MainWindow window, Action<string> log)
    {
        var dq = window.DispatcherQueue;

        log("Step 1: ClockRes hold");
        await Task.Delay(1000);

        log("Step 2: Run ClockRes inline");
        await RunOnUiAsync(dq, async () =>
        {
            if (window.MainContentFrame.Content is ToolDetailPage detail)
            {
                await detail.RunInlineForDemoAsync();
            }
        });
        await Task.Delay(2400);

        log("Step 3: Navigate to PsList");
        await RunOnUiAsync(dq, () =>
        {
            var pslist = App.Discovery.FindTool("pslist");
            if (pslist is not null) window.NavigateToTool(pslist);
        });
        await Task.Delay(1000);

        log("Step 4: Run PsList inline");
        await RunOnUiAsync(dq, async () =>
        {
            if (window.MainContentFrame.Content is ToolDetailPage detail)
            {
                await detail.RunInlineForDemoAsync();
            }
        });
        await Task.Delay(2800);
    }

    private static async Task RunExperimentalShowcaseAsync(MainWindow window, Action<string> log)
    {
        var dq = window.DispatcherQueue;

        log("Step 1: Live Monitor Processes");
        await RunOnUiAsync(dq, () => window.NavigateToTag("monitor"));
        await Task.Delay(3800);

        log("Step 2: Live Monitor Process Tree");
        await RunOnUiAsync(dq, async () =>
        {
            if (window.MainContentFrame.Content is LiveMonitorPage mon)
            {
                await mon.SwitchToSectionAsync("processes", enableTree: true);
            }
        });
        await Task.Delay(2200);

        log("Step 3: Live Monitor Connections");
        await RunOnUiAsync(dq, async () =>
        {
            if (window.MainContentFrame.Content is LiveMonitorPage mon)
            {
                await mon.SwitchToSectionAsync("connections", groupState: true);
            }
        });
        await Task.Delay(2600);

        log("Step 4: All Tools TableView (grouped)");
        await RunOnUiAsync(dq, () => window.NavigateToTag("all"));
        await Task.Delay(600);
        await RunOnUiAsync(dq, () =>
        {
            if (window.MainContentFrame.Content is AllToolsPage allPage)
            {
                allPage.SetViewMode("table", groupByCategory: true);
            }
        });
        await Task.Delay(2200);

        log("Step 5: Live Monitor Scratchpad");
        await RunOnUiAsync(dq, () => window.NavigateToTag("monitor"));
        await Task.Delay(500);
        await RunOnUiAsync(dq, async () =>
        {
            if (window.MainContentFrame.Content is LiveMonitorPage mon)
            {
                await mon.SwitchToScratchpadAsync();
            }
        });
        await Task.Delay(1600);
    }
}
#endif
