using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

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
    public string FormattedVersion => HasNumericVersion ? $"v{Version}" : Version;

    public string InstallLabel =>
        IsStorePackage
            ? HasNumericVersion ? $"{FormattedVersion} • Microsoft Store" : "Microsoft Store"
            : Version switch
            {
                "PATH" => "Found on PATH",
                "Custom" => "Custom folder",
                _ => FormattedVersion
            };

    private bool HasNumericVersion => !string.IsNullOrEmpty(Version) && char.IsDigit(Version[0]);
}

public enum MissingSuiteReason
{
    None,
    NotInstalled,
    NotFoundWhileElevated,
    CustomFolderHasNoTools,
    CustomFolderIgnoredWhileElevated
}

public static class MissingSuite
{
    public static MissingSuiteReason Classify(SuiteInstallInfo suite, string customToolsDirectory)
        => suite.IsFound ? MissingSuiteReason.None
            : (suite.IsRunningElevated, HasCustomFolder: !string.IsNullOrWhiteSpace(customToolsDirectory)) switch
            {
                (false, false) => MissingSuiteReason.NotInstalled,
                (false, true) => MissingSuiteReason.CustomFolderHasNoTools,
                // An elevated Runner skips the places a standard user can write to, so "not installed" would be a guess.
                (true, false) => MissingSuiteReason.NotFoundWhileElevated,
                (true, true) => MissingSuiteReason.CustomFolderIgnoredWhileElevated,
            };
}

public static class ToolCommandLine
{
    public static string ForPowerShell(ToolInfo tool, string arguments, bool isStorePackage, string? pathVariable)
    {
        string path = tool.FullExecutablePath;
        // The Runner names an alias for every tool, but only a Store package registers one with Windows.
        string program =
            isStorePackage && tool.AliasName.Length > 0 ? tool.AliasName.ToLowerInvariant()
            : IsOnPath(Path.GetDirectoryName(path), pathVariable) ? tool.ExecutableName.ToLowerInvariant()
            : path.All(c => char.IsLetterOrDigit(c) || c is '\\' or ':' or '.' or '-' or '_') ? path
            : $"& \"{path.Replace("`", "``").Replace("$", "`$")}\"";
        return $"{program} {arguments}";
    }

    private static bool IsOnPath(string? folder, string? pathVariable)
        => (pathVariable ?? string.Empty)
            .Split(';', StringSplitOptions.TrimEntries)
            .Any(entry => string.Equals(Path.TrimEndingDirectorySeparator(entry), folder, StringComparison.OrdinalIgnoreCase));
}

public enum CatalogEmptyReason
{
    None,
    SuiteNotInstalled,
    NoPinnedTools,
    NoFilterMatches
}

public static class CatalogEmptyState
{
    public static CatalogEmptyReason Classify(
        SuiteInstallInfo suite,
        IEnumerable<ToolInfo> allTools,
        bool pinnedOnly,
        int shownCount)
        => shownCount > 0 ? CatalogEmptyReason.None
            : !suite.IsFound ? CatalogEmptyReason.SuiteNotInstalled
            : pinnedOnly && !allTools.Any(tool => tool.IsPinned) ? CatalogEmptyReason.NoPinnedTools
            : CatalogEmptyReason.NoFilterMatches;
}
