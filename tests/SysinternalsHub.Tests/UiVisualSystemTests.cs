using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using SysinternalsHub.Models;
using SysinternalsHub.Services;
using Windows.Graphics.Imaging;
using Xunit;

namespace SysinternalsHub.Tests;

/// <summary>
/// Reads the result back through WIC, the decoder behind the BitmapImage that draws tool icons.
/// </summary>
public sealed class UiVisualSystemTests : IDisposable
{
    private static readonly Bgra Red = new(0, 0, 255, 255);
    private static readonly Bgra Green = new(0, 255, 0, 255);
    private static readonly Bgra Black = new(0, 0, 0, 255);
    private static readonly Bgra Clear = new(0, 0, 0, 0);

    private readonly string _root = Directory.CreateTempSubdirectory("syshub-tests-icons-").FullName;
    private string CacheDir => Path.Combine(_root, "icon-cache");

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public async Task LegacyIconWithoutAlpha_IsTransparentOnlyWhereItsMaskSaysSo()
    {
        string exe = CreatePe("legacy.exe", [LegacyIcon(32, (x, _) => x < 16 ? Clear : x < 24 ? Black : Red)]);

        var icon = await DecodeAsync(NativeIconExtractor.ExtractOrGetCachedBmpPath(exe, "legacy", CacheDir));

        Assert.Equal(0, icon[4, 16].A);
        Assert.Equal(Black, icon[20, 16]);
        Assert.Equal(Red, icon[28, 16]);
    }

    [Fact]
    public async Task IconWithAlphaChannel_KeepsPartialTransparency()
    {
        string exe = CreatePe("alpha.exe", [AlphaIcon(32, (x, _) => x < 16 ? Red with { A = 128 } : Red)]);

        var icon = await DecodeAsync(NativeIconExtractor.ExtractOrGetCachedBmpPath(exe, "alpha", CacheDir));

        Assert.Equal(Red with { A = 128 }, icon[4, 16]);
        Assert.Equal(Red, icon[28, 16]);
    }

    [Fact]
    public async Task IconWithAlphaChannelAndClearCorners_StaysUprightAndKeepsItsAlpha()
    {
        string exe = CreatePe("upright.exe", [AlphaIcon(32, (x, y) =>
            x is < 4 or > 27 || y is < 4 or > 27 ? Clear : y < 16 ? Red with { A = 128 } : Green)]);

        var icon = await DecodeAsync(NativeIconExtractor.ExtractOrGetCachedBmpPath(exe, "upright", CacheDir));

        Assert.Equal(Red with { A = 128 }, icon[16, 8]);
        Assert.Equal(Green, icon[16, 24]);
        Assert.Equal([0, 0, 0, 0], new[] { icon[0, 0].A, icon[31, 0].A, icon[0, 31].A, icon[31, 31].A });
    }

    [Theory]
    [InlineData(new[] { 16, 32, 48 }, 48)]
    [InlineData(new[] { 128, 32, 192, 256 }, 128)]
    [InlineData(new[] { 48, 256 }, 128)]
    [InlineData(new[] { 16 }, 16)]
    public async Task Extraction_UsesTheSharpestEntryUpTo128PixelsAndNeverUpscales(int[] sizesInFile, int expectedSize)
    {
        string exe = CreatePe("sizes.exe", [.. sizesInFile.Select(size => AlphaIcon(size, (_, _) => Red))]);

        var icon = await DecodeAsync(NativeIconExtractor.ExtractOrGetCachedBmpPath(exe, "sizes", CacheDir));

        Assert.Equal((expectedSize, expectedSize), (icon.Width, icon.Height));
        Assert.Equal(Red, icon[expectedSize / 2, expectedSize / 2]);
    }

    [Fact]
    public async Task Extraction_PrefersTheDeepestColorOfTheFirstIconGroup()
    {
        string exe = CreatePe(
            "groups.exe",
            [LegacyIcon(48, (_, _) => Black), AlphaIcon(48, (_, _) => Green with { A = 200 }), LegacyIcon(48, (_, _) => Black)],
            [AlphaIcon(128, (_, _) => Red)]);

        var icon = await DecodeAsync(NativeIconExtractor.ExtractOrGetCachedBmpPath(exe, "groups", CacheDir));

        Assert.Equal((48, 48), (icon.Width, icon.Height));
        Assert.Equal(Green with { A = 200 }, icon[24, 24]);
    }

    [Fact]
    public void PeFileWithoutAnIcon_YieldsNullAndCachesNothing()
    {
        string exe = CreatePe("no-icon.exe");

        Assert.Null(NativeIconExtractor.ExtractOrGetCachedBmpPath(exe, "no-icon", CacheDir));
        Assert.Null(NativeIconExtractor.TryGetCachedBmpPath(exe, "no-icon", CacheDir));
        Assert.Empty(Directory.GetFiles(CacheDir));
    }

    [Fact]
    public async Task OpaqueBitmapFromAnEarlierBuild_IsNeverServed()
    {
        string exe = CreatePe("upgraded.exe", [LegacyIcon(32, (x, _) => x < 16 ? Clear : Red)]);
        WriteCacheEntryOfEarlierBuild(exe, "upgraded", CacheDir);

        Assert.Null(NativeIconExtractor.TryGetCachedBmpPath(exe, "upgraded", CacheDir));

        string? current = NativeIconExtractor.ExtractOrGetCachedBmpPath(exe, "upgraded", CacheDir);
        var icon = await DecodeAsync(current);
        Assert.Equal(0, icon[4, 16].A);
        Assert.Equal(Red, icon[28, 16]);
        Assert.Equal(current, NativeIconExtractor.TryGetCachedBmpPath(exe, "upgraded", CacheDir));
    }

    [Fact]
    public async Task OverlappingExtractionsAfterAnUpgrade_AllReceiveTheSameIcon()
    {
        string exe = CreatePe("shared.exe", [LegacyIcon(32, (x, _) => x < 16 ? Clear : Red)]);
        for (int round = 0; round < 25; round++)
        {
            string cacheDir = Path.Combine(_root, $"shared-cache-{round}");
            WriteCacheEntryOfEarlierBuild(exe, "shared", cacheDir);

            string?[] paths = new string?[8];
            Parallel.For(0, paths.Length, i => paths[i] = NativeIconExtractor.ExtractOrGetCachedBmpPath(exe, "shared", cacheDir));

            var icon = await DecodeAsync(Assert.Single(paths.Distinct()));
            Assert.Equal(0, icon[4, 16].A);
        }
    }

    private static void WriteCacheEntryOfEarlierBuild(string exe, string cacheKey, string cacheDir)
    {
        var fi = new FileInfo(exe);
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{exe.ToLowerInvariant()}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}"));
        string path = Path.Combine(cacheDir, $"{cacheKey}_{Convert.ToHexString(hash, 0, 8).ToLowerInvariant()}.bmp");

        const int headers = 14 + 40, pixels = 32 * 32 * 4;
        byte[] bmp = new byte[headers + pixels];
        "BM"u8.CopyTo(bmp);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(2), bmp.Length);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(10), headers);
        WriteInfoHeader(bmp.AsSpan(14), 32, 32, 32);
        for (int i = headers + 3; i < bmp.Length; i += 4) bmp[i] = 255;

        Directory.CreateDirectory(cacheDir);
        File.WriteAllBytes(path, bmp);
    }

    private static async Task<DecodedIcon> DecodeAsync(string? bmpPath)
    {
        Assert.NotNull(bmpPath);
        using var stream = new MemoryStream(await File.ReadAllBytesAsync(bmpPath));
        var decoder = await BitmapDecoder.CreateAsync(stream.AsRandomAccessStream());
        var data = await decoder.GetPixelDataAsync(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Straight,
            new BitmapTransform(),
            ExifOrientationMode.IgnoreExifOrientation,
            ColorManagementMode.DoNotColorManage);
        return new DecodedIcon((int)decoder.PixelWidth, (int)decoder.PixelHeight, data.DetachPixelData());
    }

    private string CreatePe(string fileName, params IconImage[][] groups)
    {
        string path = Path.Combine(_root, fileName);
        File.Copy(typeof(UiVisualSystemTests).Assembly.Location, path);
        if (groups.Length == 0) return path;

        IntPtr update = BeginUpdateResource(path, false);
        Assert.NotEqual(IntPtr.Zero, update);
        ushort iconId = 1;
        for (int g = 0; g < groups.Length; g++)
        {
            byte[] directory = new byte[6 + 14 * groups[g].Length];
            BinaryPrimitives.WriteUInt16LittleEndian(directory.AsSpan(2), 1);
            BinaryPrimitives.WriteUInt16LittleEndian(directory.AsSpan(4), (ushort)groups[g].Length);
            for (int i = 0; i < groups[g].Length; i++, iconId++)
            {
                var image = groups[g][i];
                var entry = directory.AsSpan(6 + 14 * i, 14);
                entry[0] = entry[1] = (byte)image.Size;
                BinaryPrimitives.WriteUInt16LittleEndian(entry[4..], 1);
                BinaryPrimitives.WriteUInt16LittleEndian(entry[6..], image.BitCount);
                BinaryPrimitives.WriteInt32LittleEndian(entry[8..], image.Bytes.Length);
                BinaryPrimitives.WriteUInt16LittleEndian(entry[12..], iconId);
                Assert.True(UpdateResource(update, RT_ICON, iconId, 0, image.Bytes, (uint)image.Bytes.Length));
            }
            Assert.True(UpdateResource(update, RT_GROUP_ICON, 100 + g, 0, directory, (uint)directory.Length));
        }
        Assert.True(EndUpdateResource(update, false));
        return path;
    }

    private static IconImage LegacyIcon(int size, Func<int, int, Bgra> pixel) => new(size, 24, IconDib(size, 24, pixel));

    private static IconImage AlphaIcon(int size, Func<int, int, Bgra> pixel) => new(size, 32, IconDib(size, 32, pixel));

    /// <summary>An RT_ICON image: a header with doubled height, bottom-up color rows, then the bottom-up 1-bit AND mask.</summary>
    private static byte[] IconDib(int size, ushort bitCount, Func<int, int, Bgra> pixel)
    {
        int bytesPerPixel = bitCount / 8;
        int colorStride = (size * bytesPerPixel + 3) & ~3;
        int maskStride = (size + 31) / 32 * 4;
        byte[] dib = new byte[40 + (colorStride + maskStride) * size];
        WriteInfoHeader(dib, size, size * 2, bitCount);
        for (int y = 0; y < size; y++)
        {
            int row = size - 1 - y;
            for (int x = 0; x < size; x++)
            {
                var p = pixel(x, y);
                var color = dib.AsSpan(40 + row * colorStride + x * bytesPerPixel, bytesPerPixel);
                (color[0], color[1], color[2]) = (p.B, p.G, p.R);
                if (bytesPerPixel == 4) color[3] = p.A;
                if (p.A == 0) dib[40 + colorStride * size + row * maskStride + x / 8] |= (byte)(0x80 >> (x % 8));
            }
        }
        return dib;
    }

    private static void WriteInfoHeader(Span<byte> header, int width, int height, ushort bitCount)
    {
        BinaryPrimitives.WriteInt32LittleEndian(header, 40);
        BinaryPrimitives.WriteInt32LittleEndian(header[4..], width);
        BinaryPrimitives.WriteInt32LittleEndian(header[8..], height);
        BinaryPrimitives.WriteUInt16LittleEndian(header[12..], 1);
        BinaryPrimitives.WriteUInt16LittleEndian(header[14..], bitCount);
    }

    private readonly record struct Bgra(byte B, byte G, byte R, byte A);

    private sealed record IconImage(int Size, ushort BitCount, byte[] Bytes);

    private sealed record DecodedIcon(int Width, int Height, byte[] Pixels)
    {
        public Bgra this[int x, int y] => MemoryMarshal.Cast<byte, Bgra>(Pixels)[y * Width + x];
    }

    private static readonly IntPtr RT_ICON = 3;
    private static readonly IntPtr RT_GROUP_ICON = 14;

    [DllImport("kernel32.dll", EntryPoint = "BeginUpdateResourceW", CharSet = CharSet.Unicode)]
    private static extern IntPtr BeginUpdateResource(string pFileName, bool bDeleteExistingResources);

    [DllImport("kernel32.dll", EntryPoint = "UpdateResourceW")]
    private static extern bool UpdateResource(IntPtr hUpdate, IntPtr lpType, IntPtr lpName, ushort wLanguage, byte[] lpData, uint cb);

    [DllImport("kernel32.dll", EntryPoint = "EndUpdateResourceW")]
    private static extern bool EndUpdateResource(IntPtr hUpdate, bool fDiscard);
}

public sealed class SuiteInstallStateTests
{
    [Theory]
    [InlineData(true, "2026.12.0.0", "v2026.12.0.0 • Microsoft Store")]
    [InlineData(true, "Store", "Microsoft Store")]
    [InlineData(false, "WinGet Portable", "WinGet Portable")]
    [InlineData(false, "Local ZIP", "Local ZIP")]
    [InlineData(false, "PATH", "Found on PATH")]
    [InlineData(false, "Custom", "Custom folder")]
    public void InstallLabel_SaysWhereTheSuiteCameFromAndNeverClaimsASignature(bool isStorePackage, string version, string expected)
    {
        var suite = new SuiteInstallInfo
        {
            IsFound = true,
            IsStorePackage = isStorePackage,
            Version = version,
            SignatureStatus = "Microsoft Store Signed (AppxSignature.p7x)",
        };

        Assert.Equal(expected, suite.InstallLabel);
    }

    [Theory]
    [InlineData(false, false, "", MissingSuiteReason.NotInstalled)]
    [InlineData(false, true, "", MissingSuiteReason.NotFoundWhileElevated)]
    [InlineData(false, false, "  ", MissingSuiteReason.NotInstalled)]
    [InlineData(false, true, "  ", MissingSuiteReason.NotFoundWhileElevated)]
    [InlineData(false, false, @"D:\Tools", MissingSuiteReason.CustomFolderHasNoTools)]
    [InlineData(false, true, @"D:\Tools", MissingSuiteReason.CustomFolderIgnoredWhileElevated)]
    [InlineData(true, false, @"D:\Tools", MissingSuiteReason.None)]
    [InlineData(true, true, @"D:\Tools", MissingSuiteReason.None)]
    [InlineData(true, false, "", MissingSuiteReason.None)]
    [InlineData(true, true, "", MissingSuiteReason.None)]
    public void MissingSuite_Classify_ClaimsOnlyWhatTheScanCouldSee(
        bool isFound, bool isElevated, string customFolder, MissingSuiteReason expected)
    {
        var suite = new SuiteInstallInfo { IsFound = isFound, IsRunningElevated = isElevated };

        Assert.Equal(expected, MissingSuite.Classify(suite, customFolder));
    }

    [Theory]
    [InlineData(true, "Clockres.exe", @"C:\Program Files\WindowsApps\Suite\Tools\Clockres.exe", @"C:\Windows", "clockres.exe -nobanner")]
    [InlineData(true, "Clockres.exe", @"C:\Program Files\WindowsApps\Suite\Tools\Clockres64.exe", @"C:\Windows", "clockres.exe -nobanner")]
    [InlineData(true, "", @"D:\Tools\Clockres64.exe", null, @"D:\Tools\Clockres64.exe -nobanner")]
    [InlineData(false, "Clockres64.exe", @"C:\Sysinternals\Clockres64.exe", @"C:\Windows;c:\sysinternals\", "clockres64.exe -nobanner")]
    [InlineData(false, "Clockres64.exe", @"D:\Tools\Clockres64.exe", @"C:\Windows;D:\Tools\Other", @"D:\Tools\Clockres64.exe -nobanner")]
    [InlineData(false, "Clockres64.exe", @"D:\Tools\Clockres64.exe", null, @"D:\Tools\Clockres64.exe -nobanner")]
    [InlineData(false, "Clockres64.exe", @"D:\My Tools\Clockres64.exe", @"C:\Windows", @"& ""D:\My Tools\Clockres64.exe"" -nobanner")]
    [InlineData(false, "Clockres64.exe", @"D:\Tools(x64)\Clockres64.exe", @"C:\Windows", @"& ""D:\Tools(x64)\Clockres64.exe"" -nobanner")]
    [InlineData(false, "Clockres64.exe", @"D:\$Tools\Clockres64.exe", @"C:\Windows", @"& ""D:\`$Tools\Clockres64.exe"" -nobanner")]
    public void CopiedCommand_RunsFromAnyFolderInPowerShell(
        bool isStorePackage, string alias, string path, string? pathVariable, string expected)
    {
        var tool = new ToolInfo
        {
            Id = "Clockres",
            DisplayName = "ClockRes",
            ExecutableName = Path.GetFileName(path),
            FullExecutablePath = path,
            AliasName = alias,
        };

        Assert.Equal(expected, ToolCommandLine.ForPowerShell(tool, "-nobanner", isStorePackage, pathVariable));
    }
}

public sealed class UiTokenConformanceTests
{
    private static readonly string RepositoryRoot = FindRepositoryRoot();

    private static readonly string[] GovernedPages = ["Views/HomePage.xaml", "Views/AllToolsPage.xaml", "Views/WelcomeTourPage.xaml", "Views/SettingsPage.xaml"];

    private static readonly string[] GovernedFiles = ["App.xaml", "MainWindow.xaml", .. GovernedPages];

    private static readonly string[] BuildOutput = ["bin", "obj", "publish", "dist", "target"];

    private static readonly string[] GlyphFonts = ["Segoe Fluent Icons", "Segoe MDL2 Assets", "SymbolThemeFontFamily"];

    private static readonly Dictionary<string, string> SharedStyleTargets = new()
    {
        ["HubCardStyle"] = "Border",
        ["KeycapBadgeStyle"] = "Border",
    };

    private static readonly Dictionary<string, Rule> Rules = new()
    {
        ["ResourceKeys"] = new([.. XamlFilesUnder(RepositoryRoot)], UndefinedHubKeys,
            "a key that App.xaml defines, because a missing key throws when the page opens"),
        ["SharedStyles"] = new(["App.xaml"], ChangedSharedStyles,
            "the original key and TargetType, because other pages apply this style"),
        ["HexColors"] = new(GovernedFiles, HexColors,
            "a theme brush, such as {ThemeResource CardBackgroundFillColorDefaultBrush}"),
        ["CornerRadii"] = new(GovernedFiles, LiteralCornerRadii,
            "{ThemeResource ControlCornerRadius} for controls, badges and plates, or {ThemeResource OverlayCornerRadius} for cards and toasts"),
        ["FontSizes"] = new(GovernedFiles, LiteralFontSizes,
            "HubPageTitleTextBlockStyle, HubSectionTitleTextBlockStyle, HubCardTitleTextBlockStyle, BodyTextBlockStyle or HubCaptionTextBlockStyle for text, or {StaticResource HubIconSize} for a glyph"),
        ["PagePadding"] = new(GovernedPages, (page, _) => WithoutToken(ContentRoot(page), "Padding", ContentRoot(page).Attribute("Padding"), "HubPagePadding"),
            "Padding=\"{StaticResource HubPagePadding}\""),
        ["PageTitle"] = new(GovernedPages, PageTitleWithoutToken,
            "Style=\"{StaticResource HubPageTitleTextBlockStyle}\""),
        ["PageWidth"] = new(GovernedPages, PageWidthWithoutToken,
            "MaxWidth=\"{StaticResource HubPageMaxWidth}\", or HubWidePageMaxWidth for a page with a table or a card grid"),
    };

    public static TheoryData<string, string> FilesByRule()
    {
        var cases = new TheoryData<string, string>();
        foreach (var (name, rule) in Rules)
            foreach (string file in rule.Files)
                cases.Add(name, file);
        return cases;
    }

    [Theory]
    [MemberData(nameof(FilesByRule))]
    public void Xaml_StaysOnTheSharedTokens(string rule, string file)
    {
        string[] violations = Check(rule, file, ReadSource(file), ReadSource("App.xaml"));

        Assert.True(violations.Length == 0, string.Join(Environment.NewLine, violations));
    }

    [Theory]
    [InlineData("ResourceKeys", "Style=\"{StaticResource HubCardStyle}\"", "Style=\"{StaticResource HubCradStyle}\"", "HubCradStyle")]
    [InlineData("ResourceKeys", "<x:Null />", "<StaticResource x:Key=\"ButtonPadding\" ResourceKey=\"HubPagePading\" />", "HubPagePading")]
    [InlineData("SharedStyles", "x:Key=\"KeycapBadgeStyle\" TargetType=\"Border\"", "x:Key=\"KeycapBadgeStyle\" TargetType=\"Grid\"", "KeycapBadgeStyle is not a Style for Border")]
    [InlineData("HexColors", "Text=\"Title\"", "Foreground=\"#EA7C35\"", "<TextBlock Foreground=\"#EA7C35\">")]
    [InlineData("HexColors", "<x:Null />", "<Color x:Key=\"Glow\">#66B45309</Color>", "<Color>#66B45309")]
    [InlineData("CornerRadii", "Style=\"{StaticResource HubCardStyle}\"", "CornerRadius=\"6\"", "<Border CornerRadius=\"6\">")]
    [InlineData("CornerRadii", "Value=\"{ThemeResource OverlayCornerRadius}\"", "Value=\"8,8,0,0\"", "<Setter CornerRadius=\"8,8,0,0\">")]
    [InlineData("CornerRadii", "<x:Null />", "<CornerRadius x:Key=\"CardRadius\">12</CornerRadius>", "<CornerRadius>12")]
    [InlineData("FontSizes", "Text=\"Title\"", "Text=\"Title\"\n    FontSize=\"13\"", "<TextBlock FontSize=\"13\">")]
    [InlineData("FontSizes", "<x:Null />", "<Setter Target=\"TitleText.FontSize\" Value=\"15\" />", "<Setter FontSize=\"15\">")]
    [InlineData("FontSizes", "FontSize=\"20\"", "FontSize=\"12.5\"", "<FontIcon FontSize=\"12.5\">")]
    [InlineData("FontSizes", "FontFamily=\"Segoe Fluent Icons\"", "FontFamily=\"Segoe UI Variable\"", "<TextBlock FontSize=\"14\">")]
    [InlineData("PagePadding", "Padding=\"{StaticResource HubPagePadding}\"", "Padding=\"32,16,32,24\"", "Padding=\"32,16,32,24\"")]
    [InlineData("PagePadding", "Padding=\"{StaticResource HubPagePadding}\"", "Margin=\"36\"", "<StackPanel> sets no Padding")]
    [InlineData("PageTitle", "Style=\"{StaticResource HubPageTitleTextBlockStyle}\"", "Style=\"{StaticResource TitleLargeTextBlockStyle}\"", "TitleLargeTextBlockStyle")]
    [InlineData("PageWidth", "MaxWidth=\"{StaticResource HubPageMaxWidth}\"", "MaxWidth=\"1160\"", "MaxWidth=\"1160\"")]
    public void PlantedDrift_IsReportedWithItsLineAndTheTokenToUse(string rule, string conforming, string drifted, string offendingText)
    {
        Assert.Empty(Check(rule, "Page.xaml", ConformingPage, ConformingPage));

        string page = ConformingPage.Replace(conforming, drifted);
        string violation = Assert.Single(Check(rule, "Page.xaml", page, ConformingPage));

        int line = page[..(page.IndexOf(drifted, StringComparison.Ordinal) + drifted.Length)].Count(c => c == '\n') + 1;
        Assert.StartsWith($"Page.xaml:{line} ", violation);
        Assert.Contains(offendingText, violation);
        Assert.EndsWith($"Use {Rules[rule].UseInstead}.", violation);
    }

    [Fact]
    public void RemovedSharedStyle_IsReported()
    {
        string app = ConformingPage.Replace("KeycapBadgeStyle", "KeyBadgeStyle");

        Assert.Contains("KeycapBadgeStyle is not a Style for Border", Assert.Single(Check("SharedStyles", "App.xaml", app, app)));
    }

    [Fact]
    public void ToolDetailAndSettingsPages_FollowShellTokensShortcutsAndLandmarks()
    {
        string app = ReadSource("App.xaml");
        string toolDetail = ReadSource("Views/ToolDetailPage.xaml");
        string settings = ReadSource("Views/SettingsPage.xaml");

        Assert.Empty(Check("HexColors", "Views/ToolDetailPage.xaml", toolDetail, app));
        Assert.Empty(Check("CornerRadii", "Views/ToolDetailPage.xaml", toolDetail, app));
        Assert.Empty(Check("FontSizes", "Views/ToolDetailPage.xaml", toolDetail, app));
        Assert.Contains("HubPagePadding", toolDetail);
        Assert.Contains("HubPageMaxWidth", toolDetail);
        Assert.Contains("HubPageTitleTextBlockStyle", toolDetail);
        Assert.Contains("HubGlyphPlateStyle", toolDetail);
        Assert.Contains("OutcomeUnknown", toolDetail);
        Assert.Contains("AutomationProperties.LandmarkType=\"Main\"", toolDetail);
        Assert.Contains("AutomationProperties.LandmarkType=\"Main\"", settings);
        Assert.Matches("<Style TargetType=\"Button\"[^>]*>\\s*<Setter Property=\"AllowFocusWhenDisabled\" Value=\"True\"", settings);

        foreach (string shortcut in new[] { "Ctrl + K", "Ctrl + F", "Alt + Left", "Mouse Back", "F5" })
        {
            Assert.Contains(shortcut, settings);
        }
    }

    private const string ConformingPage = """
        <Page xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
            <Page.Resources>
                <Thickness x:Key="HubPagePadding">36,24,36,32</Thickness>
                <x:Double x:Key="HubPageMaxWidth">1072</x:Double>
                <Style x:Key="HubPageTitleTextBlockStyle" TargetType="TextBlock" />
                <Style x:Key="KeycapBadgeStyle" TargetType="Border" />
                <Style x:Key="HubCardStyle" TargetType="Border">
                    <Setter Property="CornerRadius" Value="{ThemeResource OverlayCornerRadius}" />
                </Style>
                <x:Null />
            </Page.Resources>
            <ScrollViewer>
                <Grid>
                    <Grid.ColumnDefinitions>
                        <ColumnDefinition Width="*" MaxWidth="{StaticResource HubPageMaxWidth}" />
                    </Grid.ColumnDefinitions>
                    <StackPanel Padding="{StaticResource HubPagePadding}">
                        <TextBlock Text="Title" Style="{StaticResource HubPageTitleTextBlockStyle}" />
                        <FontIcon Glyph="&#xE8B7;" FontSize="20" />
                        <TextBlock Text="&#xE768;" FontFamily="Segoe Fluent Icons" FontSize="14" />
                        <Border Style="{StaticResource HubCardStyle}" />
                    </StackPanel>
                </Grid>
            </ScrollViewer>
            <!-- Background="#EA7C35" CornerRadius="6" FontSize="12.5" Style="{StaticResource HubRemovedStyle}" -->
        </Page>
        """;

    private static string[] Check(string rule, string file, string xaml, string appXaml) =>
        [.. Rules[rule].Find(Parse(xaml), Parse(appXaml))
            .Select(found => $"{file}:{((IXmlLineInfo)found.At).LineNumber} {found.Text}. Use {Rules[rule].UseInstead}.")];

    private static IEnumerable<Violation> UndefinedHubKeys(XDocument xaml, XDocument app)
    {
        var defined = app.Descendants().Select(KeyOf).ToHashSet();
        return from setting in Settings(xaml)
               from key in setting.Property == "ResourceKey" ? new[] { setting.Value } : ReferencedKeys(setting.Value)
               where key.StartsWith("Hub", StringComparison.OrdinalIgnoreCase) && !defined.Contains(key)
               select new Violation(setting.At, $"{key} is not defined in App.xaml");
    }

    private static IEnumerable<Violation> ChangedSharedStyles(XDocument xaml, XDocument app) =>
        from shared in SharedStyleTargets
        let style = xaml.Descendants().FirstOrDefault(element => KeyOf(element) == shared.Key)
        where style?.Name.LocalName != "Style" || (string?)style.Attribute("TargetType") != shared.Value
        select new Violation(style ?? xaml.Root!, $"{shared.Key} is not a Style for {shared.Value}");

    private static IEnumerable<Violation> HexColors(XDocument xaml, XDocument app) =>
        from setting in Settings(xaml)
        where Regex.IsMatch(setting.Value, "^#([0-9A-Fa-f]{3,4}|[0-9A-Fa-f]{6}|[0-9A-Fa-f]{8})$")
        select new Violation(setting.At, setting.ToString());

    private static IEnumerable<Violation> LiteralCornerRadii(XDocument xaml, XDocument app) =>
        from setting in Settings(xaml)
        where setting.Property == "CornerRadius" && setting.IsLiteral
        select new Violation(setting.At, setting.ToString());

    private static IEnumerable<Violation> LiteralFontSizes(XDocument xaml, XDocument app) =>
        from setting in Settings(xaml)
        where setting.Property == "FontSize" && setting.IsLiteral
        where !(DrawsGlyph(setting.Element) && int.TryParse(setting.Value, out _))
        select new Violation(setting.At, setting.ToString());

    private static IEnumerable<Violation> PageWidthWithoutToken(XDocument page, XDocument app)
    {
        var root = ContentRoot(page);
        var columns = root.AncestorsAndSelf().Elements().Where(element => element.Name.LocalName == "Grid.ColumnDefinitions").Elements();
        return WithoutToken(root, "MaxWidth", root.Attribute("MaxWidth") ?? columns.Attributes("MaxWidth").FirstOrDefault(), "HubPageMaxWidth", "HubWidePageMaxWidth");
    }

    private static IEnumerable<Violation> WithoutToken(XElement root, string property, XAttribute? value, params string[] tokens)
    {
        if (value is null)
            yield return new Violation(root, $"<{root.Name.LocalName}> sets no {property}");
        else if (!ReferencedKeys(value.Value).Any(tokens.Contains))
            yield return new Violation(value, value.ToString());
    }

    private static IEnumerable<Violation> PageTitleWithoutToken(XDocument page, XDocument app)
    {
        var root = ContentRoot(page);
        XAttribute[] textStyles = [.. root.Descendants().Where(element => element.Name.LocalName == "TextBlock").Attributes("Style")];
        if (textStyles.Any(style => ReferencedKeys(style.Value).Contains("HubPageTitleTextBlockStyle"))) yield break;

        var title = textStyles.FirstOrDefault(style => style.Value.Contains("Title"));
        yield return title is null
            ? new Violation(root, $"<{root.Name.LocalName}> has no page title")
            : new Violation(title, title.ToString());
    }

    private static XElement ContentRoot(XDocument page)
    {
        var element = page.Root!;
        while (element.Elements().Where(child => !child.Name.LocalName.Contains('.')).ToArray() is [var onlyChild])
            element = onlyChild;
        return element;
    }

    private static bool DrawsGlyph(XElement element) => element.Name.LocalName switch
    {
        "FontIcon" => true,
        "TextBlock" or "Run" => element.AncestorsAndSelf().Attributes("FontFamily").FirstOrDefault() is { } font
            && GlyphFonts.Any(font.Value.Contains),
        "Setter" => (string?)element.Parent?.Attribute("TargetType") == "FontIcon",
        _ => false,
    };

    private static IEnumerable<Setting> Settings(XDocument xaml)
    {
        foreach (var element in xaml.Descendants())
        {
            string name = element.Name.LocalName;
            foreach (var attribute in element.Attributes())
            {
                string property = name == "Setter" && attribute.Name == "Value" ? SetterProperty(element) : LastSegment(attribute.Name.LocalName);
                yield return new Setting(element, attribute, property, attribute.Value);
            }

            string text = string.Concat(element.Nodes().OfType<XText>().Select(node => node.Value)).Trim();
            if (text.Length > 0)
                yield return new Setting(element, element, name == "Setter.Value" ? SetterProperty(element.Parent!) : LastSegment(name), text);
        }
    }

    private static string SetterProperty(XElement setter) =>
        LastSegment((string?)setter.Attribute("Property") ?? (string?)setter.Attribute("Target") ?? "");

    private static string LastSegment(string path) => path[(path.LastIndexOf('.') + 1)..].TrimEnd(')');

    private static string? KeyOf(XElement element) =>
        (string?)element.Attribute(XName.Get("Key", "http://schemas.microsoft.com/winfx/2006/xaml"));

    private static IEnumerable<string> ReferencedKeys(string value) =>
        Regex.Matches(value, @"\{(?:Static|Theme)Resource\s+(?:ResourceKey\s*=\s*)?(\w+)").Select(match => match.Groups[1].Value);

    private static XDocument Parse(string xaml) => XDocument.Parse(xaml, LoadOptions.SetLineInfo);

    private static string ReadSource(string file) => File.ReadAllText(Path.Combine(RepositoryRoot, file));

    private static IEnumerable<string> XamlFilesUnder(string directory) =>
        Directory.EnumerateFiles(directory, "*.xaml")
            .Select(path => Path.GetRelativePath(RepositoryRoot, path).Replace('\\', '/'))
            .Concat(Directory.EnumerateDirectories(directory)
                .Where(path => Path.GetFileName(path) is var name && !name.StartsWith('.') && !BuildOutput.Contains(name))
                .SelectMany(XamlFilesUnder));

    private static string FindRepositoryRoot()
    {
        string? directory = Path.GetDirectoryName(typeof(UiTokenConformanceTests).Assembly.Location);
        while (directory is not null && !File.Exists(Path.Combine(directory, "SysinternalsHub.csproj")))
            directory = Path.GetDirectoryName(directory);
        return directory ?? throw new DirectoryNotFoundException("No SysinternalsHub.csproj above the test assembly.");
    }

    private sealed record Rule(string[] Files, Func<XDocument, XDocument, IEnumerable<Violation>> Find, string UseInstead);

    private sealed record Violation(XObject At, string Text);

    private sealed record Setting(XElement Element, XObject At, string Property, string Value)
    {
        public bool IsLiteral => !Value.StartsWith('{');

        public override string ToString() => At == Element
            ? $"<{Element.Name.LocalName}>{Value}"
            : $"<{Element.Name.LocalName} {Property}=\"{Value}\">";
    }
}
