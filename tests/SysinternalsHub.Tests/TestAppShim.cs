using System;
using System.Collections.Concurrent;
using Microsoft.UI.Dispatching;

namespace SysinternalsHub;

internal sealed class MainWindow
{
    public DispatcherQueue? DispatcherQueue => null;
}

internal static class App
{
    public static MainWindow? MainWindowInstance => null;
    public static ConcurrentQueue<string> RecordedUiErrors { get; } = new();

    internal static void LogUiError(string context, Exception ex)
        => LogUiError($"{context}: {ex}");

    internal static void LogUiError(string message)
    {
        RecordedUiErrors.Enqueue(message);
    }
}
