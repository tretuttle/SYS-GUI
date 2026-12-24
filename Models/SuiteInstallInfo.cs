namespace SysinternalsHub.Models;

public sealed class SuiteInstallInfo
{
    public bool IsFound { get; init; }
    public bool IsStorePackage { get; init; }
    public bool IsWinGetPortable { get; init; }
    public string PackageFullName { get; init; } = string.Empty;
    public string Version { get; init; } = "Unknown";
    public string ToolsDirectory { get; init; } = string.Empty;
    public string ResourcesDirectory { get; init; } = string.Empty;
    public string SignatureStatus { get; init; } = "Unknown";
    public bool PowerToysInstalled { get; init; }
    public bool WindowsTerminalAvailable { get; init; }
    public bool IsRunningElevated { get; init; }
    public int TotalToolsCount { get; set; }
    public int GuiToolsCount { get; set; }
    public int CliToolsCount { get; set; }

    /// <summary>
    /// Formats numeric versions with a leading "v" (e.g. "v2026.12.0.0") while leaving
    /// non-numeric labels ("Custom", "Local ZIP", "WinGet Portable", "PATH") unprefixed.
    /// </summary>
    public string FormattedVersion =>
        !string.IsNullOrEmpty(Version) && char.IsDigit(Version[0])
            ? $"v{Version}"
            : Version;
}
