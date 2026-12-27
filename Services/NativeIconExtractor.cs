using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace SysinternalsHub.Services;

/// <summary>
/// Extracts the sharpest icon up to 128 px directly from locally installed .exe binaries
/// (used when Sysinternals was installed via WinGet ZIP or manual extract without Store PNGs).
/// Cache is keyed by exe path + size + mtime and written atomically via temp file + move.
/// </summary>
public static class NativeIconExtractor
{
    private const int MaxIconSize = 128;
    private const int BmpHeaderSize = 14 + 124;

    // Raise this when the same .exe should yield a different bitmap. Windows refuses to replace an open file,
    // so a new format needs its own file name instead of overwriting the entries of earlier builds.
    private const int CacheFormatVersion = 2;

    private static readonly string DefaultLocalAppData =
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    private static readonly string DefaultCacheDir = Path.Combine(
        DefaultLocalAppData,
        "SysHub",
        "icon-cache");

    private readonly record struct IconPixels(int Width, int Height, byte[] BottomUpBgra);

    public static string? TryGetCachedBmpPath(string exePath, string cacheKey, string? cacheDirOverride = null)
    {
        try
        {
            var (cacheDir, trustedRoot) = ResolveCacheDir(cacheDirOverride);
            if (!LocalPathSafety.EnsureSafeDirectory(cacheDir, trustedRoot, createIfMissing: false))
            {
                return null;
            }

            var outPath = ComputeVersionedCachePath(exePath, cacheKey, cacheDir);
            if (outPath is not null
                && LocalPathSafety.IsSafeFilePath(outPath, trustedRoot, mustExist: true)
                && IsValidBmpFile(outPath))
            {
                return outPath;
            }
            return null;
        }
        catch
        {
            return null;
        }
    }

    public static string? ExtractOrGetCachedBmpPath(string exePath, string cacheKey, string? cacheDirOverride = null)
    {
        string? tmpPath = null;
        try
        {
            var (cacheDir, trustedRoot) = ResolveCacheDir(cacheDirOverride);
            if (!LocalPathSafety.EnsureSafeDirectory(cacheDir, trustedRoot, createIfMissing: true))
            {
                return null;
            }

            var outPath = ComputeVersionedCachePath(exePath, cacheKey, cacheDir);
            if (outPath is null) return null;

            if (!LocalPathSafety.IsSafeFilePath(outPath, trustedRoot, mustExist: false))
            {
                return null;
            }

            if (IsValidBmpFile(outPath))
            {
                return outPath;
            }

            if (ExtractIcon(exePath) is not { } icon) return null;

            tmpPath = $"{outPath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
            WriteBmp(tmpPath, icon);

            if (!LocalPathSafety.EnsureSafeDirectory(cacheDir, trustedRoot, createIfMissing: false)
                || !LocalPathSafety.IsSafeFilePath(outPath, trustedRoot, mustExist: false))
            {
                return null;
            }

            try
            {
                File.Move(tmpPath, outPath, overwrite: true);
                tmpPath = null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && IsValidBmpFile(outPath))
            {
                // An overlapping extraction cached this icon first, and its file is in use.
            }
            return outPath;
        }
        catch (Exception ex)
        {
            App.LogUiError($"NativeIconExtractor failed for '{cacheKey}': {ex.Message}");
            return null;
        }
        finally
        {
            if (tmpPath is not null)
            {
                try { File.Delete(tmpPath); } catch { }
            }
        }
    }

    private static (string CacheDir, string? TrustedRoot) ResolveCacheDir(string? cacheDirOverride)
    {
        if (string.IsNullOrWhiteSpace(cacheDirOverride))
        {
            return (DefaultCacheDir, DefaultLocalAppData);
        }
        return (Path.GetFullPath(cacheDirOverride), null);
    }

    private static string? ComputeVersionedCachePath(string exePath, string cacheKey, string cacheDir)
    {
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath)) return null;
        var fi = new FileInfo(exePath);
        string identity = $"{exePath.ToLowerInvariant()}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}";
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(identity));
        string shortHash = Convert.ToHexString(hash.AsSpan(0, 8)).ToLowerInvariant();

        var safeKey = new StringBuilder(cacheKey.Length);
        foreach (char c in cacheKey)
        {
            if (char.IsLetterOrDigit(c) || c == '-' || c == '_') safeKey.Append(c);
        }
        string prefix = safeKey.Length > 0 ? safeKey.ToString() : "icon";
        return Path.Combine(cacheDir, $"{prefix}_{shortHash}_v{CacheFormatVersion}.bmp");
    }

    private static bool IsValidBmpFile(string path)
    {
        if (!File.Exists(path)) return false;
        var fi = new FileInfo(path);
        if (fi.Length < BmpHeaderSize + 4) return false;

        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        Span<byte> header = stackalloc byte[14];
        if (fs.Read(header) < 14) return false;
        if (header[0] != (byte)'B' || header[1] != (byte)'M') return false;
        uint declaredSize = BitConverter.ToUInt32(header.Slice(2, 4));
        return declaredSize == (uint)fi.Length;
    }

    private static IconPixels? ExtractIcon(string exePath)
    {
        IntPtr module = LoadLibraryEx(exePath, IntPtr.Zero, LOAD_LIBRARY_AS_DATAFILE | LOAD_LIBRARY_AS_IMAGE_RESOURCE);
        if (module == IntPtr.Zero) return null;
        try
        {
            byte[]? group = null;
            EnumResourceNames(module, RT_GROUP_ICON, (_, type, name, _) =>
            {
                group = ReadResource(module, name, type);
                return false; // Explorer shows the first group
            }, IntPtr.Zero);
            if (group is null || ChooseEntry(group) is not { } entry) return null;

            byte[]? image = ReadResource(module, entry.nId, RT_ICON);
            if (image is null) return null;

            // Zero keeps the entry's own size, so a small icon is never stretched.
            int targetSize = entry.Size > MaxIconSize ? MaxIconSize : 0;
            IntPtr hIcon = CreateIconFromResourceEx(image, (uint)image.Length, true, 0x00030000, targetSize, targetSize, 0);
            if (hIcon == IntPtr.Zero) return null;
            try
            {
                return ReadIconPixels(hIcon);
            }
            finally
            {
                DestroyIcon(hIcon);
            }
        }
        finally
        {
            FreeLibrary(module);
        }
    }

    private static GRPICONDIRENTRY? ChooseEntry(byte[] group)
    {
        int count = MemoryMarshal.Read<GRPICONDIR>(group).idCount;
        if (count == 0) return null;

        static int ShortfallFromMaxSize(GRPICONDIRENTRY entry) => Math.Max(0, MaxIconSize - entry.Size);
        return MemoryMarshal.Cast<byte, GRPICONDIRENTRY>(group.AsSpan(Marshal.SizeOf<GRPICONDIR>()))[..count].ToArray()
            .OrderBy(ShortfallFromMaxSize)
            .ThenBy(entry => entry.Size)
            .ThenByDescending(entry => entry.wBitCount)
            .First();
    }

    private static IconPixels? ReadIconPixels(IntPtr hIcon)
    {
        if (!GetIconInfo(hIcon, out var iconInfo)) return null;
        IntPtr hdc = GetDC(IntPtr.Zero);
        try
        {
            if (hdc == IntPtr.Zero || iconInfo.hbmColor == IntPtr.Zero) return null;
            if (GetObject(iconInfo.hbmColor, Marshal.SizeOf<BITMAP>(), out var bmp) == 0) return null;

            byte[]? pixels = ReadBottomUpBgra(hdc, iconInfo.hbmColor, bmp.bmWidth, bmp.bmHeight);
            if (pixels is null) return null;

            bool hasAlpha = false;
            for (int i = 3; i < pixels.Length && !hasAlpha; i += 4) hasAlpha = pixels[i] != 0;
            if (!hasAlpha)
            {
                byte[]? mask = ReadBottomUpBgra(hdc, iconInfo.hbmMask, bmp.bmWidth, bmp.bmHeight);
                if (mask is null) return null;
                for (int i = 0; i < pixels.Length; i += 4) pixels[i + 3] = mask[i] == 0 ? (byte)255 : (byte)0;
            }

            return new IconPixels(bmp.bmWidth, bmp.bmHeight, pixels);
        }
        finally
        {
            if (hdc != IntPtr.Zero) ReleaseDC(IntPtr.Zero, hdc);
            if (iconInfo.hbmColor != IntPtr.Zero) DeleteObject(iconInfo.hbmColor);
            if (iconInfo.hbmMask != IntPtr.Zero) DeleteObject(iconInfo.hbmMask);
        }
    }

    private static byte[]? ReadBottomUpBgra(IntPtr hdc, IntPtr hBitmap, int width, int height)
    {
        var header = new BITMAPINFOHEADER
        {
            biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
            biWidth = width,
            biHeight = height,
            biPlanes = 1,
            biBitCount = 32
        };
        var pixels = new byte[width * height * 4];
        return GetDIBits(hdc, hBitmap, 0, (uint)height, pixels, ref header, 0) == height ? pixels : null;
    }

    private static byte[]? ReadResource(IntPtr module, IntPtr name, IntPtr type)
    {
        IntPtr resource = FindResource(module, name, type);
        if (resource == IntPtr.Zero) return null;
        var bytes = new byte[SizeofResource(module, resource)];
        Marshal.Copy(LockResource(LoadResource(module, resource)), bytes, 0, bytes.Length);
        return bytes;
    }

    private static void WriteBmp(string path, IconPixels icon)
    {
        // WIC ignores the alpha channel of a 32-bit BMP that has a 40-byte BITMAPINFOHEADER.
        var info = new BITMAPV5HEADER
        {
            bV5Size = (uint)Marshal.SizeOf<BITMAPV5HEADER>(),
            bV5Width = icon.Width,
            bV5Height = icon.Height,
            bV5Planes = 1,
            bV5BitCount = 32,
            bV5Compression = BI_BITFIELDS,
            bV5SizeImage = (uint)icon.BottomUpBgra.Length,
            bV5RedMask = 0x00FF0000,
            bV5GreenMask = 0x0000FF00,
            bV5BlueMask = 0x000000FF,
            bV5AlphaMask = 0xFF000000,
            bV5CSType = LCS_sRGB
        };
        var file = new BITMAPFILEHEADER
        {
            bfType = BMP_SIGNATURE,
            bfSize = BmpHeaderSize + info.bV5SizeImage,
            bfOffBits = BmpHeaderSize
        };

        using var fs = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        fs.Write(MemoryMarshal.AsBytes(new ReadOnlySpan<BITMAPFILEHEADER>(in file)));
        fs.Write(MemoryMarshal.AsBytes(new ReadOnlySpan<BITMAPV5HEADER>(in info)));
        fs.Write(icon.BottomUpBgra);
    }

    private const uint LOAD_LIBRARY_AS_DATAFILE = 0x00000002;
    private const uint LOAD_LIBRARY_AS_IMAGE_RESOURCE = 0x00000020;
    private const ushort BMP_SIGNATURE = 0x4D42;
    private const uint BI_BITFIELDS = 3;
    private const uint LCS_sRGB = 0x73524742;
    private static readonly IntPtr RT_ICON = 3;
    private static readonly IntPtr RT_GROUP_ICON = 14;

    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    private struct GRPICONDIR
    {
        public ushort idReserved;
        public ushort idType;
        public ushort idCount;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    private struct GRPICONDIRENTRY
    {
        public byte bWidth;
        public byte bHeight;
        public byte bColorCount;
        public byte bReserved;
        public ushort wPlanes;
        public ushort wBitCount;
        public uint dwBytesInRes;
        public ushort nId;

        public readonly int Size => bWidth == 0 ? 256 : bWidth;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    private struct BITMAPFILEHEADER
    {
        public ushort bfType;
        public uint bfSize;
        public ushort bfReserved1;
        public ushort bfReserved2;
        public uint bfOffBits;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPV5HEADER
    {
        public uint bV5Size;
        public int bV5Width;
        public int bV5Height;
        public ushort bV5Planes;
        public ushort bV5BitCount;
        public uint bV5Compression;
        public uint bV5SizeImage;
        public int bV5XPelsPerMeter;
        public int bV5YPelsPerMeter;
        public uint bV5ClrUsed;
        public uint bV5ClrImportant;
        public uint bV5RedMask;
        public uint bV5GreenMask;
        public uint bV5BlueMask;
        public uint bV5AlphaMask;
        public uint bV5CSType;
        public CIEXYZTRIPLE bV5Endpoints;
        public uint bV5GammaRed;
        public uint bV5GammaGreen;
        public uint bV5GammaBlue;
        public uint bV5Intent;
        public uint bV5ProfileData;
        public uint bV5ProfileSize;
        public uint bV5Reserved;
    }

    [StructLayout(LayoutKind.Sequential, Size = 36)]
    private struct CIEXYZTRIPLE;

    [StructLayout(LayoutKind.Sequential)]
    private struct ICONINFO
    {
        public bool fIcon;
        public int xHotspot;
        public int yHotspot;
        public IntPtr hbmMask;
        public IntPtr hbmColor;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAP
    {
        public int bmType;
        public int bmWidth;
        public int bmHeight;
        public int bmWidthBytes;
        public ushort bmPlanes;
        public ushort bmBitsPixel;
        public IntPtr bmBits;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    private delegate bool EnumResNameProc(IntPtr hModule, IntPtr lpType, IntPtr lpName, IntPtr lParam);

    [DllImport("kernel32.dll", EntryPoint = "LoadLibraryExW", CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadLibraryEx(string lpLibFileName, IntPtr hFile, uint dwFlags);

    [DllImport("kernel32.dll")]
    private static extern bool FreeLibrary(IntPtr hLibModule);

    [DllImport("kernel32.dll", EntryPoint = "EnumResourceNamesW")]
    private static extern bool EnumResourceNames(IntPtr hModule, IntPtr lpType, EnumResNameProc lpEnumFunc, IntPtr lParam);

    [DllImport("kernel32.dll", EntryPoint = "FindResourceW")]
    private static extern IntPtr FindResource(IntPtr hModule, IntPtr lpName, IntPtr lpType);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LoadResource(IntPtr hModule, IntPtr hResInfo);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LockResource(IntPtr hResData);

    [DllImport("kernel32.dll")]
    private static extern uint SizeofResource(IntPtr hModule, IntPtr hResInfo);

    [DllImport("user32.dll")]
    private static extern IntPtr CreateIconFromResourceEx(byte[] presbits, uint dwResSize, bool fIcon, uint dwVer, int cxDesired, int cyDesired, uint flags);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll")]
    private static extern bool GetIconInfo(IntPtr hIcon, out ICONINFO piconinfo);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);

    [DllImport("gdi32.dll")]
    private static extern int GetObject(IntPtr hgdiobj, int cbBuffer, out BITMAP lpvObject);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("gdi32.dll")]
    private static extern int GetDIBits(IntPtr hdc, IntPtr hbmp, uint uStartScan, uint cScanLines,
        [Out] byte[] lpvBits, ref BITMAPINFOHEADER lpbi, uint uUsage);
}
