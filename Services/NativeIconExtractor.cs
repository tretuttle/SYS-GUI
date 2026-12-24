using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace SysinternalsHub.Services;

/// <summary>
/// Extracts crisp 32-bit BGRA icons directly from locally installed .exe binaries
/// (used when Sysinternals was installed via WinGet ZIP or manual extract without Store PNGs).
/// Cache is keyed by exe path + size + mtime and written atomically via temp file + move.
/// </summary>
public static class NativeIconExtractor
{
    private const int BmpHeaderSize = 14 + 40;
    private static readonly string DefaultLocalAppData =
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    private static readonly string DefaultCacheDir = Path.Combine(
        DefaultLocalAppData,
        "SysHub",
        "icon-cache");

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

            IntPtr[] large = new IntPtr[1];
            uint count = ExtractIconEx(exePath, 0, large, null, 1);
            if (count == 0 || large[0] == IntPtr.Zero) return null;

            IntPtr hIcon = large[0];
            try
            {
                if (!GetIconInfo(hIcon, out var iconInfo)) return null;
                try
                {
                    if (iconInfo.hbmColor == IntPtr.Zero) return null;
                    if (GetObject(iconInfo.hbmColor, Marshal.SizeOf<BITMAP>(), out var bmp) == 0) return null;

                    int width = bmp.bmWidth;
                    int height = bmp.bmHeight;
                    if (width <= 0 || height <= 0 || width > 256 || height > 256) return null;

                    var bmi = new BITMAPINFOHEADER
                    {
                        biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                        biWidth = width,
                        biHeight = height, // bottom-up DIB for BMP file
                        biPlanes = 1,
                        biBitCount = 32,
                        biCompression = 0 // BI_RGB
                    };

                    int pixelBytes = width * height * 4;
                    byte[] pixels = new byte[pixelBytes];
                    IntPtr hdc = GetDC(IntPtr.Zero);
                    if (hdc == IntPtr.Zero) return null;
                    try
                    {
                        int rows = GetDIBits(hdc, iconInfo.hbmColor, 0, (uint)height, pixels, ref bmi, 0);
                        if (rows == 0) return null;
                    }
                    finally
                    {
                        ReleaseDC(IntPtr.Zero, hdc);
                    }

                    // Ensure non-zero alpha if legacy icon has all-zero alpha channel
                    bool hasAlpha = false;
                    for (int i = 3; i < pixels.Length; i += 4)
                    {
                        if (pixels[i] != 0) { hasAlpha = true; break; }
                    }
                    if (!hasAlpha)
                    {
                        for (int i = 3; i < pixels.Length; i += 4) pixels[i] = 255;
                    }

                    // Write standard 32-bit BGRA BMP to a unique temp file then atomically replace
                    tmpPath = $"{outPath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
                    using (var fs = new FileStream(tmpPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    using (var bw = new BinaryWriter(fs))
                    {
                        bw.Write((ushort)0x4D42); // 'BM'
                        bw.Write((uint)(BmpHeaderSize + pixelBytes));
                        bw.Write((uint)0);
                        bw.Write((uint)BmpHeaderSize);

                        bw.Write((uint)40);
                        bw.Write(width);
                        bw.Write(height);
                        bw.Write((ushort)1);
                        bw.Write((ushort)32);
                        bw.Write((uint)0);
                        bw.Write((uint)pixelBytes);
                        bw.Write(0);
                        bw.Write(0);
                        bw.Write((uint)0);
                        bw.Write((uint)0);
                        bw.Write(pixels);
                        bw.Flush();
                    }

                    if (!LocalPathSafety.EnsureSafeDirectory(cacheDir, trustedRoot, createIfMissing: false)
                        || !LocalPathSafety.IsSafeFilePath(outPath, trustedRoot, mustExist: false))
                    {
                        return null;
                    }

                    File.Move(tmpPath, outPath, overwrite: true);
                    tmpPath = null;
                    return outPath;
                }
                finally
                {
                    if (iconInfo.hbmColor != IntPtr.Zero) DeleteObject(iconInfo.hbmColor);
                    if (iconInfo.hbmMask != IntPtr.Zero) DeleteObject(iconInfo.hbmMask);
                }
            }
            finally
            {
                DestroyIcon(hIcon);
            }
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
        return Path.Combine(cacheDir, $"{prefix}_{shortHash}.bmp");
    }

    private static bool IsValidBmpFile(string path)
    {
        if (!File.Exists(path)) return false;
        var fi = new FileInfo(path);
        if (fi.Length < BmpHeaderSize + 4) return false;

        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        Span<byte> header = stackalloc byte[14];
        if (fs.Read(header) < 14) return false;
        if (header[0] != (byte)'B' || header[1] != (byte)'M') return false;
        uint declaredSize = BitConverter.ToUInt32(header.Slice(2, 4));
        return declaredSize == (uint)fi.Length;
    }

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

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint ExtractIconEx(string lpszFile, int nIconIndex, IntPtr[]? phiconLarge, IntPtr[]? phiconSmall, uint nIcons);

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
