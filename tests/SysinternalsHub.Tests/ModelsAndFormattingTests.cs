using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.UI.Xaml;
using SysinternalsHub.Models;
using SysinternalsHub.Services;
using Windows.Graphics;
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
        Assert.Equal("\uE718", tool.PinGlyph);
        Assert.Equal("Pin to Quick access", tool.PinTooltip);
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
        Assert.Equal("Process  •  GUI  •  Admin", tool.MetadataLine);
        Assert.Equal("\uE841", tool.PinGlyph);
        Assert.Equal("Unpin from Quick access", tool.PinTooltip);
        Assert.Contains(nameof(ToolInfo.DisplayName), changed);
        Assert.Contains(nameof(ToolInfo.MetadataLine), changed);
        Assert.Contains(nameof(ToolInfo.PinGlyph), changed);
        Assert.Contains(nameof(ToolInfo.FileSizeText), changed);
    }

    [Theory]
    [InlineData("procexp", true, LaunchElevation.OnRequest, "Launch", "Run as administrator")]
    [InlineData("procexp", true, LaunchElevation.ByDefault, "Launch as administrator", "Launch without administrator rights")]
    [InlineData("procexp", true, LaunchElevation.Always, "Launch as administrator", null)]
    [InlineData("pslist", false, LaunchElevation.OnRequest, "Run in Terminal", "Run as administrator")]
    [InlineData("pslist", false, LaunchElevation.ByDefault, "Run as administrator", "Run without administrator rights")]
    [InlineData("pslist", false, LaunchElevation.Always, "Run as administrator", null)]
    [InlineData("regjump", false, LaunchElevation.OnRequest, "Launch", "Run as administrator")]
    [InlineData("regjump", false, LaunchElevation.ByDefault, "Launch as administrator", "Launch without administrator rights")]
    public void LaunchLabels_SayWhereTheToolOpensAndWithWhichRights(
        string id, bool isGui, LaunchElevation elevation, string primary, string? other)
    {
        const string Launch = "\uE768", Shield = "\uEA18";
        var tool = new ToolInfo { Id = id, DisplayName = id, ExecutableName = $"{id}.exe", FullExecutablePath = "", IsGui = isGui, LaunchElevation = elevation };

        Assert.Equal(primary, tool.PrimaryActionLabel);
        Assert.Equal(other, tool.OtherActionVisibility == Visibility.Visible ? tool.OtherActionLabel : null);
        Assert.Equal(elevation == LaunchElevation.OnRequest ? Launch : Shield, tool.PrimaryActionGlyph);
        Assert.Equal(elevation == LaunchElevation.OnRequest ? Shield : Launch, tool.OtherActionGlyph);
        Assert.Equal(elevation == LaunchElevation.OnRequest, tool.AdminActionVisibility == Visibility.Visible);
    }

    [Fact]
    public void ToolInfo_AccessibleName_SaysWhatTheCardShowsAndFollowsEachChange()
    {
        var tool = MakeTool("autoruns", "Autoruns");
        string spoken = tool.AccessibleName;
        tool.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ToolInfo.AccessibleName)) spoken = tool.AccessibleName;
        };
        Assert.Equal("Autoruns, CLI", spoken);

        tool.IsGui = true;
        Assert.Equal("Autoruns, GUI", spoken);

        tool.IsPinned = true;
        Assert.Equal("Autoruns, GUI, pinned", spoken);

        tool.RequiresAdminRecommended = true;
        Assert.Equal("Autoruns, GUI, administrator recommended, pinned", spoken);

        tool.IsPinned = false;
        Assert.Equal("Autoruns, GUI, administrator recommended", spoken);

        tool.DisplayName = "Autoruns 14";
        Assert.Equal("Autoruns 14, GUI, administrator recommended", spoken);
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
    public void CategoryGlyphs_AreDistinctFromEachOtherAndFromFixedNavItems()
    {
        var fixedNavGlyphs = XDocument.Load(RepoFile("MainWindow.xaml"))
            .Descendants()
            .Where(e => e.Name.LocalName == "NavigationViewItem")
            .SelectMany(item => item.Descendants())
            .Select(e => (string?)e.Attribute("Glyph"))
            .OfType<string>()
            .ToList();
        Assert.NotEmpty(fixedNavGlyphs);

        var sidebarGlyphs = fixedNavGlyphs.Concat(CategoryMeta.All.Select(c => c.Glyph)).ToList();
        Assert.Equal(sidebarGlyphs.Distinct(), sidebarGlyphs);
    }

    [Fact]
    public void CatalogJson_UsesConsistentCategoryGlyphsAndProperDisplayNames()
    {
        using var catalog = JsonDocument.Parse(File.ReadAllText(RepoFile("native/syshub-runner/assets/catalog.json")));
        var processCategory = catalog.RootElement.GetProperty("categories")
            .EnumerateArray()
            .Single(c => c.GetProperty("key").GetString() == "process");
        Assert.Equal(CategoryMeta.For(SysinternalsCategory.Process).Glyph, processCategory.GetProperty("glyph").GetString());

        var entries = catalog.RootElement.GetProperty("entries").EnumerateArray().ToList();
        Assert.Equal("ADRestore", entries.Single(e => e.GetProperty("id").GetString() == "adrestore").GetProperty("displayName").GetString());
        Assert.Equal("Ctrl2cap", entries.Single(e => e.GetProperty("id").GetString() == "ctrl2cap").GetProperty("displayName").GetString());
        Assert.Equal("DiskExt", entries.Single(e => e.GetProperty("id").GetString() == "diskext").GetProperty("displayName").GetString());

        foreach (var entry in entries)
        {
            string glyph = entry.GetProperty("fallbackGlyph").GetString()!;
            Assert.NotEqual("\uE9D9", glyph);
            Assert.NotEqual("\uEA18", glyph);
        }
    }

    [Fact]
    public void UiLocalStateStore_FitMaximizedBoundsToDisplay_MovesRestoredBoundsToTheCurrentDisplay()
    {
        var display1Bounds = new RectInt32(100, 50, 1320, 860);
        var display2WorkArea = new RectInt32(1920, 0, 1280, 984);

        var moved = UiLocalStateStore.FitMaximizedBoundsToDisplay(display1Bounds, display2WorkArea);

        Assert.InRange(moved.X, display2WorkArea.X, display2WorkArea.X + display2WorkArea.Width - moved.Width);
        Assert.InRange(moved.Y, display2WorkArea.Y, display2WorkArea.Y + display2WorkArea.Height - moved.Height);
        Assert.Equal(1280, moved.Width);
        Assert.Equal(860, moved.Height);

        var onDisplay2 = new RectInt32(2000, 40, 1000, 700);
        Assert.Equal(onDisplay2, UiLocalStateStore.FitMaximizedBoundsToDisplay(onDisplay2, display2WorkArea));
    }

    [Theory]
    [InlineData(144, 1.0, 144.0)]
    [InlineData(144, 1.25, 115.2)]
    [InlineData(144, 1.5, 96.0)]
    [InlineData(144, 2.0, 72.0)]
    [InlineData(138, 1.0, 138.0)]
    [InlineData(173, 1.25, 138.4)]
    [InlineData(207, 1.5, 138.0)]
    [InlineData(276, 2.0, 138.0)]
    public void UiLocalStateStore_ComputeTitleBarPaddingWidth_ConvertsPhysicalInsetToEffectivePixels(
        int rightInset, double scale, double expectedWidth)
    {
        double? actual = UiLocalStateStore.ComputeTitleBarPaddingWidth(rightInset, scale);
        Assert.NotNull(actual);
        Assert.Equal(expectedWidth, actual!.Value, precision: 4);
    }

    [Theory]
    [InlineData(0, 1.0)]
    [InlineData(-10, 1.5)]
    [InlineData(138, 0.0)]
    [InlineData(138, double.NaN)]
    public void UiLocalStateStore_ComputeTitleBarPaddingWidth_ReturnsNullForInvalidInputs(int rightInset, double scale)
    {
        Assert.Null(UiLocalStateStore.ComputeTitleBarPaddingWidth(rightInset, scale));
    }

    [Theory]
    [InlineData("procexp", "procexp")]
    [InlineData("procexp64.exe", "procexp")]
    [InlineData("processexplorer", "procexp")]
    [InlineData("  Process Explorer ", "procexp")]
    [InlineData("PSLIST.EXE", "pslist")]
    [InlineData("proc", null)]
    [InlineData("explorer", null)]
    [InlineData("nosuchtool", null)]
    [InlineData("64", null)]
    [InlineData("   ", null)]
    [InlineData(null, null)]
    public void ToolSearch_FindExact_ReturnsOnlyAToolTheQueryNamesInFull(string? query, string? expectedId)
    {
        Assert.Equal(expectedId, ToolSearch.FindExact(LoadCatalogTools("64.exe"), query)?.Id);
    }

    [Theory]
    [InlineData(".exe")]
    [InlineData("64.exe")]
    public void ToolSearch_FindExact_ResolvesEveryCatalogToolFromEachOfItsNames(string installedSuffix)
    {
        var catalog = LoadCatalogTools(installedSuffix);
        Assert.NotEmpty(catalog);

        foreach (var tool in catalog)
        {
            string[] names =
            [
                tool.Id, $"{tool.Id}.exe", $"{tool.Id}64", $"{tool.Id}64.exe",
                tool.DisplayName, tool.DisplayName.Replace(" ", ""), tool.DisplayName.ToUpperInvariant()
            ];
            Assert.All(names, name => Assert.Same(tool, ToolSearch.FindExact(catalog, name)));
        }
    }

    [Fact]
    public void ToolSearch_FindExact_ReturnsNullWhenTwoToolsShareTheName()
    {
        ToolInfo[] tools = [MakeTool("viewer", "Disk Viewer"), MakeTool("dskview", "Viewer")];
        Assert.Null(ToolSearch.FindExact(tools, "viewer"));
        Assert.Equal("dskview", ToolSearch.FindExact(tools, "dskview")?.Id);
    }

    [Fact]
    public void ToolSearch_Rank_OrdersMatchesByTierBeforeName()
    {
        ToolInfo[] tools =
        [
            MakeTool("a", "Alpha", "Watches net traffic."),
            MakeTool("b", "Internet"),
            MakeTool("c", "X Network"),
            MakeTool("netstat", "Yankee"),
            MakeTool("net", "Zulu"),
            MakeTool("d", "Bystander", "Unrelated.")
        ];

        Assert.Equal(["Zulu", "Yankee", "X Network", "Internet", "Alpha"], Names(ToolSearch.Rank(tools, "net")));
    }

    [Theory]
    [InlineData("network traffic")]
    [InlineData("network traffic ")]
    [InlineData("NETWORK Traffic")]
    public void ToolSearch_Rank_FindsAPhraseInADescription(string query)
    {
        ToolInfo[] tools =
        [
            MakeTool("tcpview", "TCPView", "Shows live Network traffic"),
            MakeTool("handle", "Handle", "Lists open files.")
        ];

        Assert.Equal(["TCPView"], Names(ToolSearch.Rank(tools, query)));
    }

    [Fact]
    public void ToolSearch_Rank_ListsPsToolsAlphabeticallyAboveDescriptionMatches()
    {
        string[] psTools =
        [
            "PsExec", "PsFile", "PsGetSid", "PsInfo", "PsKill", "PsList", "PsLoggedOn",
            "PsLogList", "PsPasswd", "PsPing", "PsService", "PsShutdown", "PsSuspend"
        ];

        var ranked = Names(ToolSearch.Rank(LoadCatalogTools(".exe").Reverse(), "ps"));

        Assert.Equal(psTools, ranked.Take(psTools.Length));
        Assert.Contains("ADExplorer", ranked.Skip(psTools.Length));
    }

    [Fact]
    public void ToolSearch_Rank_KeepsTheToolListedWhileItsFileNameIsTyped()
    {
        const string typed = "procexp64.exe";
        var catalog = LoadCatalogTools(".exe");
        for (int length = 1; length <= typed.Length; length++)
        {
            Assert.Contains("Process Explorer", Names(ToolSearch.Rank(catalog, typed[..length])));
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("--")]
    [InlineData("nosuchtool")]
    [InlineData("64")]
    public void ToolSearch_Rank_ReturnsNothingForBlankOrUnmatchedQueries(string? query)
    {
        Assert.Empty(ToolSearch.Rank(LoadCatalogTools("64.exe"), query));
    }

    [Fact]
    public void ToolSearch_Rank_FindsToolsByCategoryName()
    {
        var ranked = ToolSearch.Rank(LoadCatalogTools(".exe"), "networking");
        Assert.Contains("TCPView", Names(ranked));
    }

    [Theory]
    [InlineData(@"\\.\pipe\SysHub.v1.S-1-5-21-1004336348-1177238915-682003330-1001.s1.medium.dev-probe", "dev-probe")]
    [InlineData(@"\\.\pipe\SysHub.v1.S-1-5-21-1004336348-1177238915-682003330-1001.s12.high.high", "high")]
    [InlineData(@"SysHub.v1.S-1-5-21-1004336348-1177238915-682003330-1001.s1.medium.ui_verify", "ui_verify")]
    [InlineData(@"\\.\pipe\SysHub.v1.S-1-5-21-1004336348-1177238915-682003330-1001.s1.medium", null)]
    [InlineData(@"\\.\pipe\SysHub.v1.S-1-5-21-1004336348-1177238915-682003330-1001.s1.high", null)]
    public void UiLocalStateStore_ResolveInstanceName_ReadsTheRunnerPipeArgument(string pipeName, string? expected)
    {
        string[] args = [@"C:\Program Files\SysHub\SysHub.UI.exe", "--pipe", pipeName, "--runner-pid", "4242", "--open-target", "monitor"];
        Assert.Equal(expected, UiLocalStateStore.ResolveInstanceName(args));
    }

    [Fact]
    public void UiLocalStateStore_ResolveInstanceName_ReturnsNullWithoutAPipeArgument()
    {
        Assert.Null(UiLocalStateStore.ResolveInstanceName(Array.Empty<string>()));
        Assert.Null(UiLocalStateStore.ResolveInstanceName(new[] { @"C:\SysHub\SysHub.UI.exe", "--pipe" }));
    }

    [Theory]
    [InlineData(null, @"C:\Local\SysHub\ui-state.json")]
    [InlineData("", @"C:\Local\SysHub\ui-state.json")]
    [InlineData("dev-probe", @"C:\Local\SysHub-inst-dev-probe\ui-state.json")]
    [InlineData(@"..\my probe_2", @"C:\Local\SysHub-inst-myprobe_2\ui-state.json")]
    [InlineData(@"..\", @"C:\Local\SysHub\ui-state.json")]
    public void UiLocalStateStore_ResolvePath_UsesTheRunnersFolderForTheInstance(string? instanceName, string expected)
    {
        Assert.Equal(expected, UiLocalStateStore.ResolvePath(@"C:\Local", instanceName));
    }

    [Fact]
    public void UiLocalStateStore_Update_KeepsEveryCallersChangeAcrossRestarts()
    {
        string tempRoot = CreateTempTestDir("ui-state");
        try
        {
            string path = UiLocalStateStore.ResolvePath(tempRoot, "probe");
            var store = new UiLocalStateStore(path, trustedRoot: tempRoot);
            Assert.Equal(new UiLocalState(), store.Current);
            Assert.DoesNotContain(App.RecordedUiErrors, message => message.Contains(path));

            var placement = new WindowPlacement(-1200, 40, 1000, 700, IsMaximized: true);
            store.Update(state => state.Window = placement);
            store.Update(state => state.WelcomeBannerDismissed = true);

            var expected = new UiLocalState { Window = placement, WelcomeBannerDismissed = true };
            Assert.Equal(expected, store.Current);
            Assert.Equal(expected, new UiLocalStateStore(path, trustedRoot: tempRoot).Current);
            Assert.Equal([path], Directory.GetFiles(Path.GetDirectoryName(path)!));
        }
        finally
        {
            SafeDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public void UiLocalStateStore_Update_KeepsAChangeSavedByAnotherProcess()
    {
        string tempRoot = CreateTempTestDir("ui-state-shared");
        try
        {
            string path = Path.Combine(tempRoot, "ui-state.json");
            var normal = new UiLocalStateStore(path);
            var elevated = new UiLocalStateStore(path);

            var placement = new WindowPlacement(10, 20, 1000, 700, IsMaximized: false);
            elevated.Update(state => state.WelcomeBannerDismissed = true);
            normal.Update(state => state.Window = placement);

            var expected = new UiLocalState { Window = placement, WelcomeBannerDismissed = true };
            Assert.Equal(expected, normal.Current);
            Assert.Equal(expected, new UiLocalStateStore(path).Current);
        }
        finally
        {
            SafeDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public void UiLocalStateStore_FileLockedOnlyDuringStartup_KeepsItsStateAfterAnUpdate()
    {
        string tempRoot = CreateTempTestDir("ui-state-startup-lock");
        try
        {
            string path = Path.Combine(tempRoot, "ui-state.json");
            var placement = new WindowPlacement(10, 20, 1000, 700, IsMaximized: false);
            Assert.True(UiLocalStateStore.Save(path, new UiLocalState { Window = placement }));

            UiLocalStateStore store;
            using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                store = new UiLocalStateStore(path);
            }

            store.Update(state => state.WelcomeBannerDismissed = true);

            var expected = new UiLocalState { Window = placement, WelcomeBannerDismissed = true };
            Assert.Equal(expected, store.Current);
            Assert.Equal(expected, new UiLocalStateStore(path).Current);
        }
        finally
        {
            SafeDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public void UiLocalStateStore_UnreadableFile_IsLeftIntactAndReceivesTheChangeOnceReadable()
    {
        string tempRoot = CreateTempTestDir("ui-state-unreadable");
        try
        {
            string path = Path.Combine(tempRoot, "ui-state.json");
            Assert.True(UiLocalStateStore.Save(path, new UiLocalState { Window = new WindowPlacement(10, 20, 1000, 700, IsMaximized: false) }));
            string savedJson = File.ReadAllText(path);

            // Windows refuses to replace a file that is held open, but it does replace one whose read access is denied.
            SetReadDenied(path, denied: true);
            var store = new UiLocalStateStore(path);
            int errorsBefore = App.RecordedUiErrors.Count(message => message.Contains(path));
            store.Update(state => state.WelcomeBannerDismissed = true);
            SetReadDenied(path, denied: false);

            Assert.Equal(savedJson, File.ReadAllText(path));
            Assert.True(store.Current.WelcomeBannerDismissed);
            Assert.True(App.RecordedUiErrors.Count(message => message.Contains(path)) > errorsBefore);

            var moved = new WindowPlacement(300, 40, 900, 650, IsMaximized: true);
            store.Update(state => state.Window = moved);

            var expected = new UiLocalState { Window = moved, WelcomeBannerDismissed = true };
            Assert.Equal(expected, store.Current);
            Assert.Equal(expected, new UiLocalStateStore(path).Current);
        }
        finally
        {
            SafeDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public void UiLocalStateStore_Shared_IsOneInstancePerProcess()
    {
        Assert.Same(UiLocalStateStore.Shared, UiLocalStateStore.Shared);
    }

    [Theory]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("\0\0\0\0")]
    [InlineData("""{"welcomeBannerDismissed":true,"window":{"x":10""")]
    [InlineData("""{"welcomeBannerDismissed":true,"window":"left"}""")]
    [InlineData("""{"welcomeBannerDismissed":true,"window":{"x":99999999999}}""")]
    public void UiLocalStateStore_CorruptFile_GivesDefaultsAndTheNextUpdateRepairsIt(string contents)
    {
        string tempRoot = CreateTempTestDir("ui-state-corrupt");
        try
        {
            string path = Path.Combine(tempRoot, "ui-state.json");
            File.WriteAllText(path, contents);

            var store = new UiLocalStateStore(path);
            Assert.Equal(new UiLocalState(), store.Current);

            store.Update(state => state.WelcomeBannerDismissed = true);
            Assert.Equal(new UiLocalState { WelcomeBannerDismissed = true }, new UiLocalStateStore(path).Current);

            File.WriteAllText(path, contents);
            var placement = new WindowPlacement(10, 20, 1000, 700, IsMaximized: false);
            store.Update(state => state.Window = placement);
            Assert.Equal(
                new UiLocalState { Window = placement, WelcomeBannerDismissed = true },
                new UiLocalStateStore(path).Current);
        }
        finally
        {
            SafeDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public void UiLocalStateStore_FailedSave_KeepsTheOldFileAndLogs()
    {
        string tempRoot = CreateTempTestDir("ui-state-locked");
        try
        {
            string path = Path.Combine(tempRoot, "ui-state.json");
            var saved = new UiLocalState { Window = new WindowPlacement(1, 2, 800, 600, IsMaximized: false) };
            Assert.True(UiLocalStateStore.Save(path, saved));
            string savedJson = File.ReadAllText(path);

            var store = new UiLocalStateStore(path);
            using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                store.Update(state => state.WelcomeBannerDismissed = true);
                Assert.False(UiLocalStateStore.Save(path, new UiLocalState()));
            }

            Assert.True(store.Current.WelcomeBannerDismissed);
            Assert.Equal(savedJson, File.ReadAllText(path));
            Assert.Equal([path], Directory.GetFiles(tempRoot));
            Assert.Contains(App.RecordedUiErrors, message => message.Contains(path));
        }
        finally
        {
            SafeDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public void UiLocalStateStore_ChangesHeldAfterFailedSaves_GoOutOnceAndInOrder()
    {
        string tempRoot = CreateTempTestDir("ui-state-held");
        try
        {
            string path = Path.Combine(tempRoot, "ui-state.json");
            Assert.True(UiLocalStateStore.Save(path, new UiLocalState()));
            var store = new UiLocalStateStore(path);
            var older = new WindowPlacement(1, 2, 800, 600, IsMaximized: false);
            var newer = new WindowPlacement(3, 4, 900, 700, IsMaximized: false);
            using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                store.Update(state => state.WelcomeBannerDismissed = true);
                store.Update(state => state.Window = older);
                store.Update(state => state.Window = newer);
            }

            store.Update(_ => { });
            Assert.Equal(new UiLocalState { Window = newer, WelcomeBannerDismissed = true }, new UiLocalStateStore(path).Current);

            var fromAnotherProcess = new UiLocalState { Window = older };
            Assert.True(UiLocalStateStore.Save(path, fromAnotherProcess));
            store.Update(_ => { });
            Assert.Equal(fromAnotherProcess, new UiLocalStateStore(path).Current);
        }
        finally
        {
            SafeDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public void UiLocalStateStore_RefusesToReadOrWriteThroughAJunction()
    {
        string tempRoot = CreateTempTestDir("ui-state-junction");
        string junction = Path.Combine(tempRoot, "SysHub");
        try
        {
            string outside = Path.Combine(tempRoot, "outside");
            string outsideFile = Path.Combine(outside, "ui-state.json");
            Assert.True(UiLocalStateStore.Save(outsideFile, new UiLocalState { WelcomeBannerDismissed = true }));
            string outsideJson = File.ReadAllText(outsideFile);
            CreateDirectoryJunction(junction, outside);

            string path = UiLocalStateStore.ResolvePath(tempRoot, null);
            Assert.Equal(new UiLocalState(), new UiLocalStateStore(path, trustedRoot: tempRoot).Current);
            Assert.False(UiLocalStateStore.Save(path, new UiLocalState(), tempRoot));

            Assert.Equal(outsideJson, File.ReadAllText(outsideFile));
            Assert.Equal([outsideFile], Directory.GetFiles(outside));
        }
        finally
        {
            if (Directory.Exists(junction))
            {
                try { Directory.Delete(junction, recursive: false); } catch { }
            }
            SafeDeleteDirectory(tempRoot);
        }
    }

    public static TheoryData<string, WindowPlacement, WindowPlacement?> SavedPlacements => new()
    {
        { "inside stays put", new(100, 50, 1320, 860, false), new(100, 50, 1320, 860, false) },
        { "off the right and bottom edge", new(1000, 400, 1320, 860, true), new(600, 180, 1320, 860, true) },
        { "off the left and top edge", new(-300, -50, 1320, 860, false), new(0, 0, 1320, 860, false) },
        { "mostly on the second display", new(1800, 100, 1200, 800, false), new(1920, 100, 1200, 800, false) },
        { "larger than the display", new(-100, -100, 4000, 3000, false), new(0, 0, 1920, 1040, false) },
        { "smaller than the minimum", new(1900, 100, 200, 100, false), new(1920, 100, 640, 480, false) },
        { "display was unplugged", new(-2500, 100, 1320, 860, true), null },
        { "touches an edge from outside", new(3200, 0, 1320, 860, false), null },
        { "empty rectangle", new(100, 100, 0, 0, false), null },
        { "coordinates near the integer limit", new(int.MaxValue - 5, 0, int.MaxValue, 860, false), null }
    };

    [Theory]
    [MemberData(nameof(SavedPlacements))]
    public void UiLocalStateStore_FitToWorkAreas_BringsTheWindowOntoADisplay(
        string because, WindowPlacement saved, WindowPlacement? expected)
    {
        RectInt32[] workAreas = [new(0, 0, 1920, 1040), new(1920, 0, 1280, 984)];
        var actual = UiLocalStateStore.FitToWorkAreas(saved, workAreas, minWidth: 640, minHeight: 480);
        Assert.True(expected == actual, $"{because}: expected {expected}, got {actual}");
    }

    [Fact]
    public void UiLocalStateStore_FitToWorkAreas_HandlesSmallAndMissingDisplays()
    {
        var saved = new WindowPlacement(50, 50, 1320, 860, IsMaximized: false);
        RectInt32[] smallDisplay = [new(0, 0, 600, 400)];
        Assert.Equal(
            new WindowPlacement(0, 0, 600, 400, IsMaximized: false),
            UiLocalStateStore.FitToWorkAreas(saved, smallDisplay, minWidth: 920, minHeight: 600));
        Assert.Null(UiLocalStateStore.FitToWorkAreas(saved, Array.Empty<RectInt32>(), minWidth: 920, minHeight: 600));
    }

    [Theory]
    [InlineData(false, false, false, 0, CatalogEmptyReason.SuiteNotInstalled)]
    [InlineData(false, false, true, 0, CatalogEmptyReason.SuiteNotInstalled)]
    [InlineData(true, false, true, 0, CatalogEmptyReason.NoPinnedTools)]
    [InlineData(true, true, true, 0, CatalogEmptyReason.NoFilterMatches)]
    [InlineData(true, false, false, 0, CatalogEmptyReason.NoFilterMatches)]
    [InlineData(true, true, true, 1, CatalogEmptyReason.None)]
    [InlineData(false, false, false, 2, CatalogEmptyReason.None)]
    public void CatalogEmptyState_Classify_NamesTheCauseOfAnEmptyList(
        bool suiteFound, bool hasPinnedTool, bool pinnedOnly, int shownCount, CatalogEmptyReason expected)
    {
        var suite = new SuiteInstallInfo { IsFound = suiteFound };
        ToolInfo[] tools = [MakeTool("handle", "Handle"), MakeTool("procexp", "Process Explorer", isPinned: hasPinnedTool)];
        Assert.Equal(expected, CatalogEmptyState.Classify(suite, tools, pinnedOnly, shownCount));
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

    private static ToolInfo[] LoadCatalogTools(string executableSuffix)
    {
        using var catalog = JsonDocument.Parse(File.ReadAllText(RepoFile("native/syshub-runner/assets/catalog.json")));
        return catalog.RootElement.GetProperty("entries").EnumerateArray()
            .Select(entry =>
            {
                string id = entry.GetProperty("id").GetString()!;
                string categoryKey = entry.GetProperty("category").GetString()!;
                return MakeTool(
                    id,
                    entry.GetProperty("displayName").GetString()!,
                    entry.GetProperty("shortDescription").GetString()!,
                    id + executableSuffix,
                    CategoryMeta.All.Single(c => c.Key == categoryKey).Category);
            })
            .ToArray();
    }

    private static ToolInfo MakeTool(
        string id,
        string displayName,
        string description = "",
        string? executableName = null,
        SysinternalsCategory category = SysinternalsCategory.Miscellaneous,
        bool isPinned = false) => new()
    {
        Id = id,
        DisplayName = displayName,
        ExecutableName = executableName ?? $"{id}.exe",
        FullExecutablePath = string.Empty,
        ShortDescription = description,
        Category = category,
        IsPinned = isPinned
    };

    private static string[] Names(IEnumerable<ToolInfo> tools) => tools.Select(t => t.DisplayName).ToArray();

    private static string RepoFile(string relativePath, [CallerFilePath] string thisFile = "")
        => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", relativePath));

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

    private static void SetReadDenied(string path, bool denied)
    {
        var file = new FileInfo(path);
        var acl = file.GetAccessControl();
        var rule = new FileSystemAccessRule(
            WindowsIdentity.GetCurrent().User!, FileSystemRights.ReadData, AccessControlType.Deny);
        if (denied) acl.AddAccessRule(rule);
        else acl.RemoveAccessRule(rule);
        file.SetAccessControl(acl);
    }

    private static void SafeDeleteDirectory(string path)
    {
        if (!Directory.Exists(path)) return;
        try { Directory.Delete(path, recursive: true); } catch { }
    }
}
