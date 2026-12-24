using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using SysinternalsHub.Models;
using SysinternalsHub.Services;
using Xunit;

namespace SysinternalsHub.Tests;

public sealed class ModelsAndFormattingTests
{
    [Theory]
    [InlineData("2026.12.0.0", "v2026.12.0.0")]
    [InlineData("1.0", "v1.0")]
    [InlineData("0.9-beta", "v0.9-beta")]
    [InlineData("Custom", "Custom")]
    [InlineData("Local ZIP", "Local ZIP")]
    [InlineData("WinGet Portable", "WinGet Portable")]
    [InlineData("PATH", "PATH")]
    [InlineData("Unknown", "Unknown")]
    [InlineData("", "")]
    public void SuiteInstallInfo_FormattedVersion_PrefixesOnlyNumericVersions(string rawVersion, string expected)
    {
        var info = new SuiteInstallInfo { Version = rawVersion };
        Assert.Equal(expected, info.FormattedVersion);
    }

    [Fact]
    public void HubSettings_ThemeAndBackdropPreferences_ParseSafelyRejectNumericAndWriteCanonicalStrings()
    {
        var settings = new HubSettings { Theme = "dark", Backdrop = "mica" };
        Assert.Equal(AppThemePreference.Dark, settings.ThemePreference);
        Assert.Equal(AppBackdropPreference.Mica, settings.BackdropPreference);

        settings.Theme = " LIGHT ";
        settings.Backdrop = "ACRYLIC";
        Assert.Equal(AppThemePreference.Light, settings.ThemePreference);
        Assert.Equal(AppBackdropPreference.Acrylic, settings.BackdropPreference);

        foreach (string? badTheme in new[] { "Solarized", "1", "7", "Light, Dark", "", null })
        {
            settings.Theme = badTheme ?? string.Empty;
            Assert.False(HubSettings.TryParseThemePreference(badTheme, out var parsed));
            Assert.Equal(AppThemePreference.Default, parsed);
            Assert.Equal(AppThemePreference.Default, settings.ThemePreference);
        }

        foreach (string? badBackdrop in new[] { "Glass", "1", "7", "Mica, Acrylic", "", null })
        {
            settings.Backdrop = badBackdrop ?? string.Empty;
            Assert.False(HubSettings.TryParseBackdropPreference(badBackdrop, out var parsed));
            Assert.Equal(AppBackdropPreference.MicaAlt, parsed);
            Assert.Equal(AppBackdropPreference.MicaAlt, settings.BackdropPreference);
        }

        settings.ThemePreference = AppThemePreference.Dark;
        settings.BackdropPreference = AppBackdropPreference.Acrylic;
        Assert.Equal("Dark", settings.Theme);
        Assert.Equal("Acrylic", settings.Backdrop);

        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(settings, RunnerProtocol.JsonOptions));
        Assert.Equal("Dark", doc.RootElement.GetProperty("theme").GetString());
        Assert.Equal("Acrylic", doc.RootElement.GetProperty("backdrop").GetString());
        Assert.False(doc.RootElement.TryGetProperty("themePreference", out _));
        Assert.False(doc.RootElement.TryGetProperty("backdropPreference", out _));
    }

    [Fact]
    public void ToolInfo_ToStringAndComputedProperties_TrackMutationsCleanly()
    {
        var tool = new ToolInfo
        {
            Id = "pslist",
            DisplayName = "PsList",
            ExecutableName = "pslist.exe",
            FullExecutablePath = @"C:\Tools\pslist.exe",
            AliasName = "pslist",
            IsGui = false,
            Category = SysinternalsCategory.Process,
            RequiresAdminRecommended = false,
            FileSizeBytes = 0,
            Presets = new[] { new CommandPreset("Tree", "-t", "Show tree") }
        };

        Assert.Equal("PsList", tool.ToString());
        Assert.Equal("CLI", tool.TypeBadgeText);
        Assert.Equal("Run in Terminal", tool.PrimaryActionLabel);
        Assert.Equal("Process  •  CLI", tool.MetadataLine);
        Assert.Equal("—", tool.FileSizeText);
        Assert.Equal("pslist -t", tool.DefaultCommandExample);
        Assert.Equal("\uE734", tool.PinGlyph);
        Assert.False(tool.HasCustomIcon);

        var changed = new List<string>();
        tool.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is not null) changed.Add(e.PropertyName);
        };

        tool.DisplayName = "PsList Utility";
        Assert.Equal("PsList Utility", tool.ToString());

        tool.IsGui = true;
        tool.RequiresAdminRecommended = true;
        tool.IsPinned = true;
        tool.FileSizeBytes = 512;
        Assert.Equal("512 B", tool.FileSizeText);
        tool.FileSizeBytes = 2048;
        Assert.Equal("2 KB", tool.FileSizeText);
        tool.FileSizeBytes = 2 * 1024 * 1024 + 512 * 1024;
        Assert.Equal("2.50 MB", tool.FileSizeText);
        Assert.Equal("GUI", tool.TypeBadgeText);
        Assert.Equal("Launch", tool.PrimaryActionLabel);
        Assert.Equal("Process  •  GUI  •  Admin", tool.MetadataLine);
        Assert.Equal("\uE735", tool.PinGlyph);
        Assert.Contains(nameof(ToolInfo.DisplayName), changed);
        Assert.Contains(nameof(ToolInfo.MetadataLine), changed);
        Assert.Contains(nameof(ToolInfo.PinGlyph), changed);
        Assert.Contains(nameof(ToolInfo.FileSizeText), changed);
    }

    [Fact]
    public void CategoryMeta_For_ResolvesAllDefinedCategoriesAndFallsBackToMiscellaneous()
    {
        foreach (SysinternalsCategory cat in Enum.GetValues<SysinternalsCategory>())
        {
            var meta = CategoryMeta.For(cat);
            Assert.Equal(cat, meta.Category);
            Assert.False(string.IsNullOrWhiteSpace(meta.Key));
            Assert.False(string.IsNullOrWhiteSpace(meta.DisplayName));
            Assert.False(string.IsNullOrWhiteSpace(meta.ShortName));
            Assert.False(string.IsNullOrWhiteSpace(meta.Glyph));
        }

        Assert.Equal(SysinternalsCategory.Miscellaneous, CategoryMeta.For((SysinternalsCategory)999).Category);
        Assert.Equal(SysinternalsCategory.Miscellaneous, CategoryMeta.For((SysinternalsCategory)(-42)).Category);
    }

    [Fact]
    public void NativeIconExtractor_ExtractsValidBmpAndRecoversFromCorruptCacheFiles()
    {
        string exePath = FindWindowsGuiBinaryWithIcon();
        string tempRoot = CreateTempTestDir("icon-recover");
        try
        {
            string cacheDir = Path.Combine(tempRoot, "icon-cache");

            string? extracted = NativeIconExtractor.ExtractOrGetCachedBmpPath(exePath, "test_gui", cacheDir);
            Assert.NotNull(extracted);
            Assert.True(File.Exists(extracted));
            AssertValidBmpHeader(extracted);
            Assert.Equal(extracted, NativeIconExtractor.TryGetCachedBmpPath(exePath, "test_gui", cacheDir));

            File.WriteAllText(extracted, "NOT_A_VALID_BMP_PAYLOAD");
            Assert.Null(NativeIconExtractor.TryGetCachedBmpPath(exePath, "test_gui", cacheDir));

            string? recovered1 = NativeIconExtractor.ExtractOrGetCachedBmpPath(exePath, "test_gui", cacheDir);
            Assert.Equal(extracted, recovered1);
            AssertValidBmpHeader(recovered1!);

            byte[] badHeader = new byte[64];
            badHeader[0] = (byte)'B';
            badHeader[1] = (byte)'M';
            BitConverter.TryWriteBytes(badHeader.AsSpan(2, 4), 999999u);
            File.WriteAllBytes(extracted, badHeader);
            Assert.Null(NativeIconExtractor.TryGetCachedBmpPath(exePath, "test_gui", cacheDir));

            string? recovered2 = NativeIconExtractor.ExtractOrGetCachedBmpPath(exePath, "test_gui", cacheDir);
            Assert.Equal(extracted, recovered2);
            AssertValidBmpHeader(recovered2!);

            Assert.Empty(Directory.GetFiles(cacheDir, "*.tmp"));
        }
        finally
        {
            SafeDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public void NativeIconExtractorAndLocalPathSafety_RejectNtfsJunctionReparsePoints()
    {
        string exePath = FindWindowsGuiBinaryWithIcon();
        string tempRoot = CreateTempTestDir("icon-reparse");
        string junctionPath = Path.Combine(tempRoot, "junction-cache");
        try
        {
            string realTarget = Path.Combine(tempRoot, "real-target");
            Directory.CreateDirectory(realTarget);
            CreateDirectoryJunction(junctionPath, realTarget);

            Assert.True(LocalPathSafety.HasReparsePoint(junctionPath));
            Assert.False(LocalPathSafety.EnsureSafeDirectory(junctionPath, createIfMissing: false));
            Assert.False(LocalPathSafety.EnsureSafeDirectory(junctionPath, createIfMissing: true));

            string? directResult = NativeIconExtractor.ExtractOrGetCachedBmpPath(exePath, "junction_direct", junctionPath);
            Assert.Null(directResult);
            Assert.Null(NativeIconExtractor.TryGetCachedBmpPath(exePath, "junction_direct", junctionPath));
            Assert.Empty(Directory.GetFileSystemEntries(realTarget));

            string nestedUnderJunction = Path.Combine(junctionPath, "nested", "icon-cache");
            string? nestedResult = NativeIconExtractor.ExtractOrGetCachedBmpPath(exePath, "junction_nested", nestedUnderJunction);
            Assert.Null(nestedResult);
            Assert.Empty(Directory.GetFileSystemEntries(realTarget));

            string logUnderJunction = Path.Combine(junctionPath, "ui-error.log");
            Assert.False(LocalPathSafety.TryAppendTextLineSafe(logUnderJunction, "should-not-write\n"));
            Assert.Empty(Directory.GetFileSystemEntries(realTarget));

            string safeLog = Path.Combine(tempRoot, "safe-dir", "ui-error.log");
            Assert.True(LocalPathSafety.TryAppendTextLineSafe(safeLog, "safe-line\n", trustedRoot: tempRoot));
            Assert.Equal("safe-line\n", File.ReadAllText(safeLog));
        }
        finally
        {
            if (Directory.Exists(junctionPath))
            {
                try { Directory.Delete(junctionPath, recursive: false); } catch { }
            }
            SafeDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public void LocalPathSafety_JunctionTrustedRoot_RefusesWithZeroFilesystemSideEffects()
    {
        string tempRoot = CreateTempTestDir("root-junc");
        string juncRoot = Path.Combine(tempRoot, "junc-root");
        try
        {
            string outsideTarget = Path.Combine(tempRoot, "outside-target");
            Directory.CreateDirectory(outsideTarget);
            CreateDirectoryJunction(juncRoot, outsideTarget);

            string childUnderJuncRoot = Path.Combine(juncRoot, "LeakedDir");
            Assert.False(LocalPathSafety.EnsureSafeDirectory(childUnderJuncRoot, trustedRoot: juncRoot, createIfMissing: true));
            Assert.Empty(Directory.GetFileSystemEntries(outsideTarget));

            string nestedLogUnderJuncRoot = Path.Combine(juncRoot, "NestedSub", "ui-error.log");
            Assert.False(LocalPathSafety.TryAppendTextLineSafe(nestedLogUnderJuncRoot, "should-not-exist\n", trustedRoot: juncRoot));
            Assert.Empty(Directory.GetFileSystemEntries(outsideTarget));
        }
        finally
        {
            if (Directory.Exists(juncRoot))
            {
                try { Directory.Delete(juncRoot, recursive: false); } catch { }
            }
            SafeDeleteDirectory(tempRoot);
        }
    }

    private static string FindWindowsGuiBinaryWithIcon()
    {
        string[] candidates =
        {
            Path.Combine(Environment.SystemDirectory, "notepad.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"),
            Path.Combine(Environment.SystemDirectory, "taskmgr.exe")
        };

        string? found = candidates.FirstOrDefault(File.Exists);
        Assert.False(string.IsNullOrEmpty(found), "Expected a standard Windows GUI binary for icon extraction test.");
        return found!;
    }

    private static void AssertValidBmpHeader(string bmpPath)
    {
        byte[] bytes = File.ReadAllBytes(bmpPath);
        Assert.True(bytes.Length >= 58, $"Expected BMP >= 58 bytes, got {bytes.Length}");
        Assert.Equal((byte)'B', bytes[0]);
        Assert.Equal((byte)'M', bytes[1]);
        uint declaredSize = BitConverter.ToUInt32(bytes, 2);
        Assert.Equal((uint)bytes.Length, declaredSize);
        ushort bitCount = BitConverter.ToUInt16(bytes, 28);
        Assert.Equal((ushort)32, bitCount);
    }

    private static string CreateTempTestDir(string prefix)
    {
        string path = Path.Combine(Path.GetTempPath(), $"syshub-tests-{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void CreateDirectoryJunction(string junctionPath, string targetPath)
    {
        var psi = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe"),
            Arguments = $"/d /c mklink /J \"{junctionPath}\" \"{targetPath}\"",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        using var proc = Process.Start(psi);
        Assert.NotNull(proc);
        Assert.True(proc!.WaitForExit(5000), "mklink /J timed out.");
        Assert.Equal(0, proc.ExitCode);
    }

    private static void SafeDeleteDirectory(string path)
    {
        if (!Directory.Exists(path)) return;
        try { Directory.Delete(path, recursive: true); } catch { }
    }
}
