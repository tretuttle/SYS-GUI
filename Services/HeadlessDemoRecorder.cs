#if DEBUG || ENABLE_HEADLESS_CAPTURE
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Geometry;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using SysinternalsHub.Views;
using Windows.Graphics;
using Windows.Graphics.DirectX;
using WinRT.Interop;

namespace SysinternalsHub.Services;

/// <summary>
/// Captures one shot from Scripts/demo/shots.json. It drives the window through its own controls and reads
/// the pixels with PrintWindow, so it works on a Win32 desktop that nobody sees. Scripts/Capture-Demos.ps1
/// starts SysHub on such a desktop, because a window can take the foreground only on its own desktop.
///
/// SysHub.exe forwards <c>--headless-demo &lt;shot id&gt; &lt;capture folder&gt;</c>. The folder holds
/// shots.json and receives the stills or the lossless clip, plus <c>&lt;shot id&gt;.result.json</c>.
/// SysHub.exe exits 0 whatever happens here, so a caller must read the result file.
/// </summary>
internal static class HeadlessDemoRecorder
{
    public static async Task RunAsync(MainWindow window, string shotId, string captureFolder)
    {
        string? error = null;
        ShotDirector? director = null;
        try
        {
            // Frames must arrive on time while builds or tests keep every core busy.
            Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.High;

            var table = JsonSerializer.Deserialize<ShotTable>(
                await File.ReadAllTextAsync(Path.Combine(captureFolder, "shots.json")),
                JsonSerializerOptions.Web)!;
            var shot = table.Shots.FirstOrDefault(s => s.Id == shotId)
                ?? throw new ShotFailedException($"shot '{shotId}' is not in shots.json");
            await using var capture = await WindowCapture.StartAsync(window, table.Window, table.FramesPerSecond);
            director = new ShotDirector(window, table, capture, captureFolder);
            await director.RunAsync(shot);
        }
        catch (ShotFailedException ex)
        {
            error = ex.Message;
        }
        catch (Exception ex)
        {
            error = ex.ToString();
        }

        File.WriteAllText(
            Path.Combine(captureFolder, $"{shotId}.result.json"),
            JsonSerializer.Serialize(new
            {
                shot = shotId,
                error,
                toolsDirectory = App.Discovery.InstallInfo.ToolsDirectory,
                toolCount = App.Discovery.Tools.Count,
                recording = director?.Report
            }));
        Environment.ExitCode = error is null ? 0 : 1;

        try { await App.Runner.QuitAppAsync(); } catch { }
        window.ForceCloseFromRunner();
    }
}

file sealed record ShotTable(
    PixelSize Window, int FramesPerSecond, Dictionary<string, string> Backdrop, string[] StandIns, Shot[] Shots);
file sealed record PixelSize(int Width, int Height);
file sealed record Shot(string Id, Step[] Steps, Dictionary<string, string>? Stills, Clip? Clip);
file sealed record Clip(string Theme, double Seconds, Step[] Beats);
file sealed record Step(string Do, string Target = "", string? Value = null, double At = 0)
{
    public override string ToString() => $"{Do} {Target} {Value}".Trim();
}

file sealed class ShotFailedException(string message) : Exception(message);

file static class Wait
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    /// <summary>Polls until <paramref name="missing"/> returns null. Until then it says what is missing.</summary>
    public static async Task ForAsync(string what, Func<string?> missing)
    {
        var clock = Stopwatch.StartNew();
        while (missing() is { } reason)
        {
            if (clock.Elapsed > Timeout)
            {
                throw new ShotFailedException($"gave up waiting for {what} after {Timeout.TotalSeconds} s: {reason}");
            }
            await Task.Delay(50);
        }
    }
}

file sealed class ShotDirector
{
    private static readonly TimeSpan QuietPeriod = TimeSpan.FromMilliseconds(500);
    private const double MaxGapMs = 600;
    private static readonly TimeSpan SampleGap = TimeSpan.FromMilliseconds(450);
    private static readonly TimeSpan KeyInterval = TimeSpan.FromMilliseconds(35);

    private static readonly Dictionary<string, Type> PagesByTag = new()
    {
        ["home"] = typeof(HomePage),
        ["all"] = typeof(AllToolsPage),
        ["monitor"] = typeof(LiveMonitorPage),
        ["settings"] = typeof(SettingsPage),
        ["tool"] = typeof(ToolDetailPage)
    };

    private readonly MainWindow _window;
    private readonly ShotTable _table;
    private readonly string _folder;
    private readonly WindowCapture _capture;
    private readonly Dictionary<string, Func<Step, Task>> _verbs;
    private readonly Dictionary<string, Func<Step, string?>> _conditions;
    private Type? _page;
    private string? _toolId;
    private Windows.UI.Color _backdrop;
    private bool _recording;

    public RecordingReport? Report { get; private set; }

    public ShotDirector(MainWindow window, ShotTable table, WindowCapture capture, string folder)
    {
        _window = window;
        _table = table;
        _capture = capture;
        _folder = folder;

        _verbs = new()
        {
            ["navigate"] = NavigateAsync,
            ["choose"] = ChooseAsync,
            ["press"] = PressAsync,
            ["type"] = TypeAsync,
            ["scroll"] = ScrollAsync,
            ["reveal"] = RevealAsync,
            ["sample"] = SampleAsync,
            ["inspect"] = InspectAsync,
            ["await"] = AwaitAsync
        };

        // Each condition returns null once it holds, or says what is still missing.
        _conditions = new()
        {
            ["catalog"] = _ => App.Discovery.Tools.Count > 0 ? null : "no tools discovered",
            ["connections"] = _ => App.MonitorStore.Connections.Count > 0 ? null : "no connections",
            ["console-full"] = _ => Find<ScrollViewer>("ConsoleScrollViewer").ScrollableHeight > 0 ? null : "the output still fits",
            ["run-finished"] = _ => Find<TextBlock>("ConsoleStatusText").Text is var status && status.Contains("exit code 0")
                ? null
                : $"the console says '{status}'",
            ["inspection"] = _ => App.Inspector.State == ProcessInspectorState.Ready
                && App.Inspector.SignatureState == ProcessInspectorTabState.Ready
                    ? null
                    : $"process {App.Inspector.State}, signature {App.Inspector.SignatureState}",
            ["modules"] = _ => App.Inspector.DllsState == ProcessInspectorTabState.Ready
                ? null
                : $"modules {App.Inspector.DllsState}"
        };
    }

    public async Task RunAsync(Shot shot)
    {
        await ApplyThemeAsync(shot.Stills?.Keys.First() ?? shot.Clip!.Theme);
        foreach (var step in shot.Steps)
        {
            await RunStepAsync(step);
        }

        foreach (var (theme, file) in shot.Stills ?? [])
        {
            await ApplyThemeAsync(theme);
            await SettleAsync();
            RequireHealthyPage();
            string pngPath = Path.Combine(_folder, file);
            await _capture.SavePngAsync(pngPath);
            WindowTextSidecar.SaveForStill(pngPath, _window.Content);
        }

        if (shot.Clip is not null)
        {
            await ApplyThemeAsync(shot.Clip.Theme);
            await SettleAsync();
            await RecordClipAsync(shot.Clip, Path.Combine(_folder, $"{shot.Id}.mkv"));
        }
    }

    private async Task RunStepAsync(Step step)
    {
        if (!_verbs.TryGetValue(step.Do, out var verb))
        {
            throw new ShotFailedException($"shots.json uses the unknown verb '{step.Do}'");
        }

        try
        {
            await verb(step);
        }
        catch (ShotFailedException ex)
        {
            throw new ShotFailedException($"step '{step}': {ex.Message}");
        }
    }

    private async Task NavigateAsync(Step step)
    {
        string tag = step.Target.Split(':')[0];
        _toolId = tag == "tool" ? step.Target[5..] : null;
        if (_toolId is not null)
        {
            RequireStandIn(_toolId);
            if (App.Discovery.FindTool(_toolId) is null)
            {
                throw new ShotFailedException($"tool '{_toolId}' is not in the catalog");
            }
        }

        _page = PagesByTag[tag];
        _window.NavigateToTag(step.Target, step.Value);
        await Wait.ForAsync(_page.Name, () => _window.MainContentFrame.Content is Page { IsLoaded: true } page && page.GetType() == _page
            ? null
            : $"the window shows {_window.MainContentFrame.Content?.GetType().Name ?? "nothing"}");
    }

    private Task ChooseAsync(Step step)
    {
        switch (Find<Control>(step.Target))
        {
            case SelectorBar tabs:
                tabs.SelectedItem = tabs.Items.FirstOrDefault(tab => tab.Name == step.Value)
                    ?? throw new ShotFailedException($"'{step.Target}' has no tab named '{step.Value}'");
                break;
            case ListViewBase list:
                list.SelectedItem = list.Items.OfType<FrameworkElement>().FirstOrDefault(item => item.Tag as string == step.Value)
                    ?? throw new ShotFailedException($"'{step.Target}' has no item tagged '{step.Value}'");
                break;
            case var other:
                throw new ShotFailedException($"'{step.Target}' is a {other.GetType().Name}, not a tab bar or a segmented control");
        }
        return Task.CompletedTask;
    }

    private async Task PressAsync(Step step)
    {
        RequireSafePress(step);
        var control = Find<Control>(step.Target);
        await Wait.ForAsync($"'{step.Target}'", () => control.IsEnabled ? null : "it is disabled");

        // A clip has no pointer in it, so show the viewer which control is used.
        if (_recording)
        {
            // A split button has separate states for its two halves. Invoke presses the first half.
            string half = control is SplitButton ? "Primary" : "";
            VisualStateManager.GoToState(control, $"{half}PointerOver", true);
            await Task.Delay(260);
            VisualStateManager.GoToState(control, $"{half}Pressed", true);
            await Task.Delay(140);
        }

        var peer = FrameworkElementAutomationPeer.CreatePeerForElement(control);
        if (peer.GetPattern(PatternInterface.Invoke) is IInvokeProvider button)
        {
            button.Invoke();
        }
        else if (peer.GetPattern(PatternInterface.Toggle) is IToggleProvider toggle)
        {
            toggle.Toggle();
        }
        else
        {
            throw new ShotFailedException($"'{step.Target}' is not a button");
        }

        if (_recording)
        {
            VisualStateManager.GoToState(control, "Normal", true);
        }
    }

    private async Task TypeAsync(Step step)
    {
        var box = Find<TextBox>(step.Target);
        var clock = Stopwatch.StartNew();
        for (int length = 0; length <= step.Value!.Length; length++)
        {
            box.Text = step.Value[..length];
            var early = length * KeyInterval - clock.Elapsed;
            if (early > TimeSpan.Zero) await Task.Delay(early);
        }
    }

    private Task ScrollAsync(Step step)
    {
        var viewer = Descendants(_window.MainContentFrame).OfType<ScrollViewer>().MaxBy(v => v.ScrollableHeight);
        if (viewer is null || viewer.ScrollableHeight <= 0)
        {
            throw new ShotFailedException($"{_page?.Name} has nothing to scroll");
        }

        viewer.ChangeView(null, viewer.VerticalOffset + viewer.ViewportHeight * double.Parse(step.Value!), null, disableAnimation: !_recording);
        return Task.CompletedTask;
    }

    private Task RevealAsync(Step step)
    {
        Find<FrameworkElement>(step.Target).StartBringIntoView(new BringIntoViewOptions
        {
            AnimationDesired = _recording,
            VerticalAlignmentRatio = 1.0
        });
        return Task.CompletedTask;
    }

    /// <summary>
    /// Fills the Live Monitor charts. It asks for each sample, because the timer waits two seconds between
    /// samples and five seconds on a busy computer.
    /// </summary>
    private async Task SampleAsync(Step step)
    {
        var samples = App.MonitorStore.TimeLabels;
        while (samples.Count < int.Parse(step.Value!))
        {
            int before = samples.Count;
            await App.MonitorStore.RefreshOnceAsync();
            await Wait.ForAsync("a sample", () => samples.Count > before ? null : $"the chart still has {before}");
            await Task.Delay(SampleGap);
        }
    }

    /// <summary>Selects the first process with the given name and opens the Process Inspector on it.</summary>
    private async Task InspectAsync(Step step)
    {
        if (_window.MainContentFrame.Content is not LiveMonitorPage page)
        {
            throw new ShotFailedException($"{_page?.Name} has no Process Inspector");
        }

        var process = App.MonitorStore.Processes.FirstOrDefault(p => p.Name == step.Target)
            ?? throw new ShotFailedException($"no process is named '{step.Target}'");
        await page.OpenInspectorAsync(process.Pid);
    }

    private Task AwaitAsync(Step step)
    {
        if (!_conditions.TryGetValue(step.Target, out var condition))
        {
            throw new ShotFailedException($"shots.json waits for the unknown condition '{step.Target}'");
        }
        return Wait.ForAsync(step.Target, () => condition(step));
    }

    private async Task ApplyThemeAsync(string theme)
    {
        var requested = Enum.Parse<ElementTheme>(theme, ignoreCase: true);

        // The Settings page and the theme menu show the saved theme, so painting the window alone would contradict them.
        if (!await App.Settings.PatchAsync(new RunnerSettingsPatch { Theme = requested.ToString() }))
        {
            throw new ShotFailedException($"the runner did not save the theme '{theme}'");
        }
        _window.SetThemeForHeadlessCapture(requested);

        // Mica tints the window with the operator's wallpaper. An opaque root keeps the wallpaper out of the media.
        var rgb = Convert.FromHexString(_table.Backdrop[theme].TrimStart('#'));
        _backdrop = Windows.UI.Color.FromArgb(255, rgb[0], rgb[1], rgb[2]);
        ((Panel)_window.Content).Background = new SolidColorBrush(_backdrop);
    }

    /// <summary>
    /// Waits until the window shows every change made so far and stops moving. The backdrop color proves that
    /// the theme and the opaque root have reached the screen.
    /// </summary>
    private async Task SettleAsync()
    {
        await NextRenderAsync();
        _capture.ExpectChange();
        await Wait.ForAsync("a still window", () =>
            _capture.StillFor < QuietPeriod ? "it keeps changing"
            : _capture.TopEdgeColor != _backdrop ? $"its top edge is {_capture.TopEdgeColor}, not {_backdrop}"
            : null);
    }

    /// <summary>The second tick proves that XAML finished the frame that the first tick opened.</summary>
    private static async Task NextRenderAsync()
    {
        int ticks = 0;
        var rendered = new TaskCompletionSource();
        void OnRendering(object? sender, object args)
        {
            if (++ticks == 2) rendered.SetResult();
        }

        CompositionTarget.Rendering += OnRendering;
        await rendered.Task;
        CompositionTarget.Rendering -= OnRendering;
    }

    private void RequireHealthyPage()
    {
        if (_window.MainContentFrame.Content?.GetType() != _page)
        {
            throw new ShotFailedException($"the window left {_page?.Name}");
        }

        var warning = Descendants(_window.Content).OfType<InfoBar>().FirstOrDefault(bar =>
            bar is { IsOpen: true, Severity: InfoBarSeverity.Warning or InfoBarSeverity.Error });
        if (warning is not null)
        {
            throw new ShotFailedException($"the window shows a warning: {warning.Title} {warning.Message}");
        }
    }

    private async Task RecordClipAsync(Clip clip, string path)
    {
        int frameCount = (int)Math.Round(clip.Seconds * _table.FramesPerSecond);
        using var ffmpeg = Process.Start(new ProcessStartInfo("ffmpeg", (string[])
        [
            "-y", "-f", "rawvideo", "-pixel_format", "bgra",
            "-video_size", $"{_table.Window.Width}x{_table.Window.Height}",
            "-framerate", $"{_table.FramesPerSecond}", "-i", "pipe:0",
            "-c:v", "libx264rgb", "-preset", "ultrafast", "-qp", "0", path
        ])
        {
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardError = true
        })!;
        var ffmpegLog = ffmpeg.StandardError.ReadToEndAsync();

        _recording = true;
        var clock = Stopwatch.StartNew();
        var seenText = new HashSet<string>(StringComparer.Ordinal);
        WindowTextSidecar.AppendForClip(path, _window.Content, seenText);
        var recording = _capture.Record(frameCount);
        var encoding = Task.Run(() => EncodeAsync(recording.Frames, ffmpeg.StandardInput.BaseStream));
        try
        {
            foreach (var beat in clip.Beats)
            {
                var wait = TimeSpan.FromSeconds(beat.At) - clock.Elapsed;
                if (wait > TimeSpan.Zero) await Task.Delay(wait);
                await RunStepAsync(beat);
                WindowTextSidecar.AppendForClip(path, _window.Content, seenText);
                if (clock.Elapsed.TotalSeconds > clip.Seconds)
                {
                    throw new ShotFailedException($"beat '{beat}' ended at {clock.Elapsed.TotalSeconds:F1} s, after the {clip.Seconds} s clip");
                }
            }

            Report = await recording.Finished;
            WindowTextSidecar.AppendForClip(path, _window.Content, seenText);
            if (Report.LongestGapMs > MaxGapMs)
            {
                throw new ShotFailedException($"the computer is too busy to record: the window froze for {Report.LongestGapMs} ms");
            }
            RequireHealthyPage();
            await encoding;
            await ffmpeg.WaitForExitAsync();
        }
        catch
        {
            ffmpeg.Kill();
            throw;
        }

        if (ffmpeg.ExitCode != 0)
        {
            throw new ShotFailedException($"ffmpeg failed: {await ffmpegLog}");
        }
    }

    private static async Task EncodeAsync(ChannelReader<byte[]> queue, Stream encoder)
    {
        try
        {
            await using (encoder)
            {
                await foreach (var frame in queue.ReadAllAsync())
                {
                    await encoder.WriteAsync(frame);
                }
            }
        }
        catch (IOException)
        {
            // ffmpeg ended early. Its exit code and its log say why.
        }
    }

    private void RequireStandIn(string toolId)
    {
        if (!_table.StandIns.Contains(toolId, StringComparer.Ordinal))
        {
            throw new ShotFailedException($"tool '{toolId}' has no stand-in");
        }
    }

    private void RequireSafePress(Step step)
    {
        if (_page != typeof(ToolDetailPage) || _toolId is null || step.Target != "RunButton")
        {
            throw new ShotFailedException($"pressing '{step.Target}' on {_page?.Name ?? "nothing"} is not allowed during capture");
        }
        RequireStandIn(_toolId);
    }

    private T Find<T>(string name) where T : FrameworkElement
        => Descendants(_window.Content).OfType<FrameworkElement>().FirstOrDefault(e => e.Name == name) switch
        {
            T match => match,
            null => throw new ShotFailedException($"element '{name}' is missing from {_page?.Name}"),
            var other => throw new ShotFailedException($"element '{name}' is a {other.GetType().Name}, not a {typeof(T).Name}")
        };

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            yield return child;
            foreach (var descendant in Descendants(child))
            {
                yield return descendant;
            }
        }
    }
}

file sealed record RecordingReport(double PicturesPerSecond, double LongestGapMs);

/// <summary>
/// Turns pictures that arrive unevenly into a constant frame rate. A late picture fills every interval that
/// passed without one.
/// </summary>
file sealed class Recording(int frameCount, TimeSpan interval)
{
    private readonly Channel<byte[]> _frames = Channel.CreateUnbounded<byte[]>();
    private readonly TaskCompletionSource<RecordingReport> _finished = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private int _written;
    private int _pictures;
    private int _longestGap;

    public ChannelReader<byte[]> Frames => _frames.Reader;
    public Task<RecordingReport> Finished => _finished.Task;

    public void Add(byte[] picture)
    {
        if (_written == frameCount) return;
        int due = Math.Min(frameCount, (int)(_clock.Elapsed / interval) + 1);
        _pictures++;
        _longestGap = Math.Max(_longestGap, due - _written);
        for (; _written < due; _written++) _frames.Writer.TryWrite(picture);
        if (_written < frameCount) return;

        _frames.Writer.Complete();
        _finished.SetResult(new RecordingReport(
            Math.Round(_pictures / (frameCount * interval.TotalSeconds), 1),
            Math.Round(_longestGap * interval.TotalMilliseconds)));
    }
}

/// <summary>Photographs the client area of the window at a constant rate on its own thread.</summary>
file sealed class WindowCapture : IAsyncDisposable
{
    private const uint ClientAreaOnly = 1;
    private const uint RenderFullContent = 2;
    private const float CornerRadius = 8;

    private static readonly Windows.UI.Color FrameColor = Windows.UI.Color.FromArgb(107, 47, 47, 47);

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapHeader
    {
        public int Size, Width, Height;
        public short Planes, BitCount;
        public int Compression, ImageSize, XPixelsPerMeter, YPixelsPerMeter, ColorsUsed, ColorsImportant;
    }

    private readonly IntPtr _window;
    private readonly PixelSize _size;
    private readonly TimeSpan _interval;
    private readonly IntPtr _context;
    private readonly IntPtr _bitmap;
    private readonly IntPtr _pixels;
    private readonly Thread _thread;
    private volatile bool _stopped;
    private volatile Recording? _recording;
    private byte[]? _latest;
    private int _repeats;

    /// <summary>Counts equal pictures and not time, so a computer too busy to take pictures never looks still.</summary>
    public TimeSpan StillFor => Volatile.Read(ref _repeats) * _interval;

    /// <summary>A pixel above the title bar controls, where only the window backdrop shows.</summary>
    public Windows.UI.Color TopEdgeColor
    {
        get
        {
            var bgra = _latest.AsSpan((3 * _size.Width + _size.Width / 2) * 4, 4);
            return Windows.UI.Color.FromArgb(255, bgra[2], bgra[1], bgra[0]);
        }
    }

    private WindowCapture(IntPtr window, PixelSize size, int picturesPerSecond)
    {
        _window = window;
        _size = size;
        _interval = TimeSpan.FromSeconds(1.0 / picturesPerSecond);
        var header = new BitmapHeader
        {
            Size = Marshal.SizeOf<BitmapHeader>(),
            Width = size.Width,
            Height = -size.Height,
            Planes = 1,
            BitCount = 32
        };
        _context = CreateCompatibleDC(IntPtr.Zero);
        _bitmap = CreateDIBSection(_context, ref header, 0, out _pixels, IntPtr.Zero, 0);
        SelectObject(_context, _bitmap);
        _thread = new Thread(TakePictures) { IsBackground = true, Name = "demo capture" };
        _thread.Start();
    }

    public static async Task<WindowCapture> StartAsync(MainWindow window, PixelSize size, int picturesPerSecond)
    {
        await Wait.ForAsync("the window", () => window.Content is FrameworkElement { IsLoaded: true } ? null : "it has not loaded");

        double scale = window.Content.XamlRoot.RasterizationScale;
        if (scale != 1.0)
        {
            throw new ShotFailedException($"the display is at {scale:P0} scaling, and shots need 100% scaling");
        }

        // ResizeClient adds a title bar that this window does not have.
        var (outer, client) = (window.AppWindow.Size, window.AppWindow.ClientSize);
        window.AppWindow.Resize(new SizeInt32(
            size.Width + outer.Width - client.Width,
            size.Height + outer.Height - client.Height));
        await Wait.ForAsync("the window size", () => window.AppWindow.ClientSize is var now && now.Width == size.Width && now.Height == size.Height
            ? null
            : $"it is {now.Width}x{now.Height}, not {size.Width}x{size.Height}");

        var capture = new WindowCapture(WindowNative.GetWindowHandle(window), size, picturesPerSecond);
        await Wait.ForAsync("a picture", () => Volatile.Read(ref capture._latest) is null ? "PrintWindow returned none" : null);
        return capture;
    }

    public void ExpectChange() => Volatile.Write(ref _repeats, 0);

    public Recording Record(int frameCount) => _recording = new Recording(frameCount, _interval);

    private void TakePictures()
    {
        var clock = Stopwatch.StartNew();
        byte[] next = new byte[_size.Width * _size.Height * 4];
        while (!_stopped)
        {
            var started = clock.Elapsed;
            if (PrintWindow(_window, _context, ClientAreaOnly | RenderFullContent))
            {
                Marshal.Copy(_pixels, next, 0, next.Length);
                if (_latest is not null && next.AsSpan().SequenceEqual(_latest))
                {
                    Interlocked.Increment(ref _repeats);
                }
                else
                {
                    Volatile.Write(ref _latest, next);
                    Volatile.Write(ref _repeats, 0);
                    next = new byte[next.Length];
                }
                _recording?.Add(_latest!);
            }

            // Thread.Sleep can overshoot by half an interval, which would cost a recording every fifth picture.
            while (clock.Elapsed - started < _interval)
            {
                if (_recording is null) Thread.Sleep(1);
                else Thread.SpinWait(500);
            }
        }
    }

    /// <summary>PrintWindow leaves out the rounded corners and the thin border that Windows draws, so a still adds them.</summary>
    public async Task SavePngAsync(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var device = CanvasDevice.GetSharedDevice();
        using var picture = CanvasBitmap.CreateFromBytes(
            device, _latest, _size.Width, _size.Height, DirectXPixelFormat.B8G8R8A8UIntNormalized, 96, CanvasAlphaMode.Ignore);
        using var framed = new CanvasRenderTarget(device, _size.Width, _size.Height, 96);
        using (var canvas = framed.CreateDrawingSession())
        {
            canvas.Clear(Colors.Transparent);
            using var inside = CanvasGeometry.CreateRoundedRectangle(
                device, 1, 1, _size.Width - 2, _size.Height - 2, CornerRadius - 1, CornerRadius - 1);
            using (canvas.CreateLayer(1, inside))
            {
                canvas.DrawImage(picture);
            }
            canvas.DrawRoundedRectangle(0.5f, 0.5f, _size.Width - 1, _size.Height - 1, CornerRadius - 0.5f, CornerRadius - 0.5f, FrameColor, 1);
        }
        await framed.SaveAsync(path, CanvasBitmapFileFormat.Png);
    }

    /// <summary>PrintWindow needs the UI thread, so the UI thread must not block while the last picture is taken.</summary>
    public async ValueTask DisposeAsync()
    {
        _stopped = true;
        await Task.Run(_thread.Join);
        DeleteDC(_context);
        DeleteObject(_bitmap);
    }

    [DllImport("user32.dll")]
    private static extern bool PrintWindow(IntPtr window, IntPtr context, uint flags);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr context);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateDIBSection(IntPtr context, ref BitmapHeader header, uint usage, out IntPtr pixels, IntPtr section, uint offset);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr context, IntPtr value);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr value);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr context);
}

file static class WindowTextSidecar
{
    public static void SaveForStill(string pngPath, DependencyObject root)
        => File.WriteAllLines($"{pngPath}.txt", CollectLines(root));

    public static void AppendForClip(string mkvPath, DependencyObject root, HashSet<string> seen)
    {
        var added = CollectLines(root).Where(seen.Add).ToArray();
        if (added.Length > 0)
        {
            File.AppendAllLines($"{mkvPath}.txt", added);
        }
    }

    private static List<string> CollectLines(DependencyObject root)
    {
        var lines = new List<string>();
        Walk(root, lines);
        return lines;
    }

    private static void Walk(DependencyObject node, List<string> lines)
    {
        if (node is UIElement { Visibility: Visibility.Collapsed } or UIElement { Opacity: 0 })
        {
            return;
        }
        switch (node)
        {
            case TextBlock tb when !string.IsNullOrWhiteSpace(tb.Text):
                AddLines(tb.Text, lines);
                break;
            case TextBox box when !string.IsNullOrWhiteSpace(box.Text):
                AddLines(box.Text, lines);
                break;
            case RichTextBlock rtb:
                foreach (var block in rtb.Blocks.OfType<Paragraph>())
                {
                    AddInlineText(block.Inlines, lines);
                }
                break;
            case InfoBar { IsOpen: true } bar:
                if (!string.IsNullOrWhiteSpace(bar.Title)) AddLines(bar.Title, lines);
                if (!string.IsNullOrWhiteSpace(bar.Message)) AddLines(bar.Message, lines);
                break;
            case ContentControl { Content: string s } when !string.IsNullOrWhiteSpace(s):
                AddLines(s, lines);
                break;
        }
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
        {
            Walk(VisualTreeHelper.GetChild(node, i), lines);
        }
    }

    private static void AddInlineText(InlineCollection inlines, List<string> lines)
    {
        foreach (var inline in inlines)
        {
            switch (inline)
            {
                case Run run when !string.IsNullOrWhiteSpace(run.Text):
                    AddLines(run.Text, lines);
                    break;
                case Span span:
                    AddInlineText(span.Inlines, lines);
                    break;
            }
        }
    }

    private static void AddLines(string text, List<string> lines)
    {
        foreach (var line in text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            lines.Add(line);
        }
    }
}
#endif
