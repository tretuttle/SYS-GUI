#nullable enable
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace SysHubDemo;

/// <summary>What the console display and the current session are doing.</summary>
public static class Desktop
{
    private const uint DeviceNotifyCallback = 2;
    private const int WtsCurrentSession = -1;
    private const int WtsSessionInfoEx = 25;
    private const int SessionFlagsOffset = 16;
    private const int PowerSettingDataOffset = 20;

    private delegate uint PowerCallback(IntPtr context, uint type, IntPtr setting);

    [StructLayout(LayoutKind.Sequential)]
    private struct PowerSubscription
    {
        public PowerCallback Callback;
        public IntPtr Context;
    }

    /// <summary>Windows reports the current state to every new subscriber, so subscribing once reads it.</summary>
    public static bool IsDisplayOn()
    {
        var consoleDisplayState = new Guid("6fe69556-704a-47a0-8f24-c28d936fda47");
        using var reported = new ManualResetEventSlim();
        int state = 0;
        var subscription = new PowerSubscription
        {
            Callback = (_, _, setting) =>
            {
                state = Marshal.ReadInt32(setting, PowerSettingDataOffset);
                reported.Set();
                return 0;
            }
        };
        if (PowerSettingRegisterNotification(ref consoleDisplayState, DeviceNotifyCallback, ref subscription, out var handle) != 0)
        {
            throw new InvalidOperationException("Windows did not report the display state.");
        }
        reported.Wait(TimeSpan.FromSeconds(5));
        PowerSettingUnregisterNotification(handle);
        GC.KeepAlive(subscription.Callback);
        return state != 0;
    }

    public static bool IsSessionLocked()
    {
        if (!WTSQuerySessionInformationW(IntPtr.Zero, WtsCurrentSession, WtsSessionInfoEx, out var info, out _))
        {
            throw new InvalidOperationException("Windows did not report the session state.");
        }
        int flags = Marshal.ReadInt32(info, SessionFlagsOffset);
        WTSFreeMemory(info);
        return flags == 0;
    }

    [DllImport("powrprof.dll")]
    private static extern uint PowerSettingRegisterNotification(ref Guid setting, uint flags, ref PowerSubscription recipient, out IntPtr handle);

    [DllImport("powrprof.dll")]
    private static extern uint PowerSettingUnregisterNotification(IntPtr handle);

    [DllImport("wtsapi32.dll")]
    private static extern bool WTSQuerySessionInformationW(IntPtr server, int session, int infoClass, out IntPtr buffer, out int bytes);

    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(IntPtr memory);
}

/// <summary>
/// Owns the processes of one run and the private Win32 desktop that they run on. A window can take the
/// foreground only on its own desktop, so the operator keeps the keyboard. Windows ends every process when
/// this object closes, which also covers a script that is killed. The display stays on for the whole run.
/// </summary>
public sealed class RunGuard : IDisposable
{
    private const int ExtendedLimitInformation = 9;
    private const int LimitFlagsOffset = 16;
    private const int ExtendedLimitSize = 144;
    private const int KillOnJobClose = 0x2000;
    private const int PowerRequestDisplayRequired = 0;
    private const int PowerRequestSystemRequired = 1;
    private const uint GenericAll = 0x10000000;
    private const uint CreateSuspended = 0x4;
    private const uint CreateUnicodeEnvironment = 0x400;
    private const uint CreateNoWindow = 0x08000000;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ReasonContext
    {
        public uint Version;
        public uint Flags;
        [MarshalAs(UnmanagedType.LPWStr)] public string Reason;
        private readonly IntPtr _unionTail1;
        private readonly IntPtr _unionTail2;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        public int Size;
        public string? Reserved, Desktop, Title;
        public int X, Y, Width, Height, Columns, Rows, Fill, Flags;
        public short ShowWindow, Reserved2Size;
        public IntPtr Reserved2, Input, Output, Error;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public IntPtr Process, Thread;
        public int ProcessId, ThreadId;
    }

    private readonly List<Process> _processes = [];
    private readonly string _desktopName = $"SysHubDemo-{Environment.ProcessId}";
    private readonly IntPtr _desktop;
    private readonly IntPtr _job;
    private readonly IntPtr _powerRequest;
    private bool _disposed;

    public RunGuard()
    {
        _desktop = CreateDesktopW(_desktopName, IntPtr.Zero, IntPtr.Zero, 0, GenericAll, IntPtr.Zero);
        if (_desktop == IntPtr.Zero) throw new Win32Exception();

        _job = CreateJobObjectW(IntPtr.Zero, null);
        var limits = Marshal.AllocHGlobal(ExtendedLimitSize);
        Marshal.Copy(new byte[ExtendedLimitSize], 0, limits, ExtendedLimitSize);
        Marshal.WriteInt32(limits, LimitFlagsOffset, KillOnJobClose);
        bool limited = SetInformationJobObject(_job, ExtendedLimitInformation, limits, ExtendedLimitSize);
        Marshal.FreeHGlobal(limits);
        if (!limited) throw new Win32Exception();

        var reason = new ReasonContext { Flags = 1, Reason = "SysHub is recording its demo media." };
        _powerRequest = PowerCreateRequest(ref reason);
        PowerSetRequest(_powerRequest, PowerRequestDisplayRequired);
        PowerSetRequest(_powerRequest, PowerRequestSystemRequired);
    }

    /// <summary>Starts a program on the private desktop. It joins the job before its first instruction runs.</summary>
    public Process Start(ProcessStartInfo info)
    {
        var commandLine = new StringBuilder($"\"{info.FileName}\" {info.Arguments}");
        foreach (string argument in info.ArgumentList) commandLine.Append($" \"{argument}\"");
        var environment = Marshal.StringToHGlobalUni(string.Concat(
            info.Environment.OrderBy(v => v.Key, StringComparer.OrdinalIgnoreCase).Select(v => $"{v.Key}={v.Value}\0")) + "\0");
        var startup = new StartupInfo { Size = Marshal.SizeOf<StartupInfo>(), Desktop = $"winsta0\\{_desktopName}" };
        bool created = CreateProcessW(null, commandLine, IntPtr.Zero, IntPtr.Zero, false,
            CreateSuspended | CreateNoWindow | CreateUnicodeEnvironment, environment, null, ref startup, out var child);
        int error = Marshal.GetLastPInvokeError();
        Marshal.FreeHGlobal(environment);
        if (!created) throw new Win32Exception(error, $"Could not start {info.FileName}.");

        var process = Process.GetProcessById(child.ProcessId);
        _ = process.Handle;
        _processes.Add(process);
        bool owned = AssignProcessToJobObject(_job, child.Process);
        if (owned) ResumeThread(child.Thread);
        else process.Kill();
        CloseHandle(child.Thread);
        CloseHandle(child.Process);
        return owned ? process : throw new InvalidOperationException($"Could not take ownership of {info.FileName}.");
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CloseHandle(_job);
        foreach (var process in _processes)
        {
            process.WaitForExit(10_000);
            process.Dispose();
        }
        _processes.Clear();
        CloseHandle(_powerRequest);
        CloseDesktop(_desktop);
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateDesktopW(string name, IntPtr device, IntPtr mode, uint flags, uint access, IntPtr security);

    [DllImport("user32.dll")]
    private static extern bool CloseDesktop(IntPtr desktop);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessW(string? application, StringBuilder commandLine, IntPtr processSecurity, IntPtr threadSecurity,
        bool inheritHandles, uint flags, IntPtr environment, string? directory, ref StartupInfo startup, out ProcessInformation child);

    [DllImport("kernel32.dll")]
    private static extern uint ResumeThread(IntPtr thread);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateJobObjectW(IntPtr security, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(IntPtr job, int infoClass, IntPtr info, int length);

    [DllImport("kernel32.dll")]
    private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

    [DllImport("kernel32.dll")]
    private static extern IntPtr PowerCreateRequest(ref ReasonContext context);

    [DllImport("kernel32.dll")]
    private static extern bool PowerSetRequest(IntPtr request, int type);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);
}

/// <summary>
/// Counts how often the operator's foreground changes, and how often it goes to a program in one folder.
/// The hook sees only the desktop of the thread that sets it, which is the operator's.
/// </summary>
public sealed class ForegroundWatch : IDisposable
{
    private const uint EventSystemForeground = 3;
    private const uint QuitMessage = 0x12;
    private const uint QueryLimitedInformation = 0x1000;

    private delegate void WinEventCallback(IntPtr hook, uint kind, IntPtr window, int objectId, int childId, uint thread, uint time);

    [StructLayout(LayoutKind.Sequential)]
    private struct Message
    {
        public IntPtr Window;
        public uint Id;
        public IntPtr First, Second;
        public uint Time;
        public int X, Y;
    }

    private readonly string _folder;
    private readonly Thread _thread;
    private uint _threadId;

    public int Changes { get; private set; }
    public int Taken { get; private set; }

    public ForegroundWatch(string folder)
    {
        _folder = folder;
        using var ready = new ManualResetEventSlim();
        _thread = new Thread(() =>
        {
            _threadId = GetCurrentThreadId();
            WinEventCallback callback = OnForeground;
            var hook = SetWinEventHook(EventSystemForeground, EventSystemForeground, IntPtr.Zero, callback, 0, 0, 0);
            ready.Set();
            while (GetMessageW(out _, IntPtr.Zero, 0, 0) > 0) { }
            UnhookWinEvent(hook);
            GC.KeepAlive(callback);
        }) { IsBackground = true };
        _thread.Start();
        ready.Wait();
    }

    private void OnForeground(IntPtr hook, uint kind, IntPtr window, int objectId, int childId, uint thread, uint time)
    {
        Changes++;
        GetWindowThreadProcessId(window, out uint processId);
        var process = OpenProcess(QueryLimitedInformation, false, processId);
        var path = new StringBuilder(1024);
        int length = path.Capacity;
        if (QueryFullProcessImageNameW(process, 0, path, ref length)
            && path.ToString().StartsWith(_folder, StringComparison.OrdinalIgnoreCase))
        {
            Taken++;
        }
        CloseHandle(process);
    }

    public void Dispose()
    {
        PostThreadMessageW(_threadId, QuitMessage, IntPtr.Zero, IntPtr.Zero);
        _thread.Join(2000);
    }

    [DllImport("user32.dll")]
    private static extern IntPtr SetWinEventHook(uint first, uint last, IntPtr module, WinEventCallback callback, uint process, uint thread, uint flags);

    [DllImport("user32.dll")]
    private static extern bool UnhookWinEvent(IntPtr hook);

    [DllImport("user32.dll")]
    private static extern int GetMessageW(out Message message, IntPtr window, uint first, uint last);

    [DllImport("user32.dll")]
    private static extern bool PostThreadMessageW(uint thread, uint message, IntPtr first, IntPtr second);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("kernel32.dll")]
    private static extern IntPtr OpenProcess(uint access, bool inherit, uint processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern bool QueryFullProcessImageNameW(IntPtr process, uint flags, StringBuilder path, ref int length);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);
}

/// <summary>Measurements that tell a finished page from a blank one, and a dark page from a light one.</summary>
public sealed record ImageFacts(int Width, int Height, double Brightness, double FlatShare)
{
    // The page area. The navigation pane and the title bar draw even when a page is empty.
    private const double PageLeft = 0.25;
    private const double PageTop = 0.10;

    public static ImageFacts Read(string path)
    {
        using var bitmap = new Bitmap(path);
        var data = bitmap.LockBits(new Rectangle(0, 0, bitmap.Width, bitmap.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        var pixels = new int[bitmap.Width * bitmap.Height];
        Marshal.Copy(data.Scan0, pixels, 0, pixels.Length);
        bitmap.UnlockBits(data);

        double brightness = 0;
        var pageColors = new Dictionary<int, int>();
        int pagePixels = 0;
        int left = (int)(bitmap.Width * PageLeft), top = (int)(bitmap.Height * PageTop);
        for (int y = 0; y < bitmap.Height; y++)
        {
            for (int x = 0; x < bitmap.Width; x++)
            {
                int pixel = pixels[y * bitmap.Width + x];
                brightness += ((pixel >> 16 & 255) * 0.299 + (pixel >> 8 & 255) * 0.587 + (pixel & 255) * 0.114) / 255;
                if (x < left || y < top) continue;
                int color = pixel & 0xF8F8F8;
                pageColors[color] = pageColors.GetValueOrDefault(color) + 1;
                pagePixels++;
            }
        }

        int flattest = 0;
        foreach (int count in pageColors.Values) flattest = Math.Max(flattest, count);
        return new ImageFacts(bitmap.Width, bitmap.Height, brightness / pixels.Length, (double)flattest / pagePixels);
    }

    public static void AssertCompletePng(string path)
    {
        byte[] bytes = System.IO.File.ReadAllBytes(path);
        byte[] signature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        if (bytes.Length < signature.Length + 12 || !bytes.AsSpan(0, signature.Length).SequenceEqual(signature))
        {
            throw new System.IO.InvalidDataException($"'{path}' is not a valid PNG file.");
        }

        int offset = signature.Length;
        bool sawEnd = false;
        while (offset < bytes.Length)
        {
            if (sawEnd || offset + 12 > bytes.Length)
            {
                throw new System.IO.InvalidDataException($"'{path}' is truncated or has trailing data.");
            }
            uint length = ReadUInt32BigEndian(bytes, offset);
            long chunkEnd = (long)offset + 12L + length;
            if (chunkEnd > bytes.Length)
            {
                throw new System.IO.InvalidDataException($"'{path}' is truncated inside a PNG chunk.");
            }
            uint actualCrc = Crc32(bytes.AsSpan(offset + 4, (int)length + 4));
            uint expectedCrc = ReadUInt32BigEndian(bytes, offset + 8 + (int)length);
            if (actualCrc != expectedCrc)
            {
                throw new System.IO.InvalidDataException($"'{path}' has a corrupted PNG chunk.");
            }
            string type = Encoding.ASCII.GetString(bytes, offset + 4, 4);
            sawEnd = type == "IEND" && length == 0;
            offset = (int)chunkEnd;
        }
        if (!sawEnd)
        {
            throw new System.IO.InvalidDataException($"'{path}' ended without an IEND chunk.");
        }
    }

    private static uint ReadUInt32BigEndian(byte[] bytes, int offset)
        => ((uint)bytes[offset] << 24) | ((uint)bytes[offset + 1] << 16) | ((uint)bytes[offset + 2] << 8) | bytes[offset + 3];

    private static uint Crc32(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFFu;
        foreach (byte b in data)
        {
            crc ^= b;
            for (int i = 0; i < 8; i++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
            }
        }
        return ~crc;
    }
}
