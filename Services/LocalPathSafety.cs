using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace SysinternalsHub.Services;

public static class LocalPathSafety
{
    private const uint INVALID_FILE_ATTRIBUTES = 0xFFFFFFFF;
    private const uint FILE_ATTRIBUTE_DIRECTORY = 0x00000010;
    private const uint FILE_ATTRIBUTE_REPARSE_POINT = 0x00000400;
    private const uint FILE_ATTRIBUTE_NORMAL = 0x00000080;
    private const uint FILE_FLAG_OPEN_REPARSE_POINT = 0x00200000;
    private const uint FILE_FLAG_BACKUP_SEMANTICS = 0x02000000;
    private const uint FILE_APPEND_DATA = 0x00000004;
    private const uint FILE_SHARE_READ = 0x00000001;
    private const uint FILE_SHARE_WRITE = 0x00000002;
    private const uint FILE_SHARE_DELETE = 0x00000004;
    private const uint OPEN_EXISTING = 3;
    private const uint OPEN_ALWAYS = 4;
    private const int ERROR_FILE_NOT_FOUND = 2;
    private const int ERROR_PATH_NOT_FOUND = 3;
    private const uint FILE_NAME_NORMALIZED = 0x0;

    /// <summary>
    /// Returns true if the path exists and has <see cref="FileAttributes.ReparsePoint"/>
    /// without following symlinks or junctions.
    /// </summary>
    public static bool HasReparsePoint(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        uint attrs = GetFileAttributesW(path);
        return attrs != INVALID_FILE_ATTRIBUTES && (attrs & FILE_ATTRIBUTE_REPARSE_POINT) != 0;
    }

    /// <summary>
    /// Verifies that <paramref name="targetDir"/> (and every directory segment under
    /// <paramref name="trustedRoot"/>, or under the volume root when <paramref name="trustedRoot"/> is null)
    /// is free of NTFS reparse points. Optionally creates missing directory segments top-down safely.
    /// </summary>
    public static bool EnsureSafeDirectory(string targetDir, string? trustedRoot = null, bool createIfMissing = true)
    {
        if (string.IsNullOrWhiteSpace(targetDir)) return false;

        try
        {
            string fullTarget = NormalizeDirectoryPath(targetDir);
            string? fullRoot = string.IsNullOrWhiteSpace(trustedRoot) ? null : NormalizeDirectoryPath(trustedRoot);

            if (fullRoot is not null)
            {
                if (!IsSameOrChildPath(fullTarget, fullRoot))
                {
                    return false;
                }

                if (!TryGetAttributes(fullRoot, out uint rootAttrs, out _)
                    || (rootAttrs & FILE_ATTRIBUTE_REPARSE_POINT) != 0
                    || (rootAttrs & FILE_ATTRIBUTE_DIRECTORY) == 0)
                {
                    return false;
                }

                using var preRootHandle = OpenDirectoryHandleNoFollow(fullRoot);
                if (preRootHandle.IsInvalid
                    || !GetFileInformationByHandle(preRootHandle, out var preRootInfo)
                    || (preRootInfo.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) != 0
                    || (preRootInfo.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) == 0)
                {
                    return false;
                }
            }

            string? boundary = fullRoot ?? NormalizeDirectoryPath(Path.GetPathRoot(fullTarget) ?? string.Empty);
            var segments = CollectSegmentsTopDown(fullTarget, boundary);

            foreach (string segment in segments)
            {
                if (TryGetAttributes(segment, out uint attrs, out int err))
                {
                    if ((attrs & FILE_ATTRIBUTE_REPARSE_POINT) != 0)
                    {
                        return false;
                    }
                    if ((attrs & FILE_ATTRIBUTE_DIRECTORY) == 0)
                    {
                        return false;
                    }
                }
                else if (err is ERROR_FILE_NOT_FOUND or ERROR_PATH_NOT_FOUND)
                {
                    if (!createIfMissing)
                    {
                        return false;
                    }

                    Directory.CreateDirectory(segment);
                    if (!TryGetAttributes(segment, out uint createdAttrs, out _)
                        || (createdAttrs & FILE_ATTRIBUTE_REPARSE_POINT) != 0
                        || (createdAttrs & FILE_ATTRIBUTE_DIRECTORY) == 0)
                    {
                        return false;
                    }
                }
                else
                {
                    return false;
                }
            }

            using var dirHandle = OpenDirectoryHandleNoFollow(fullTarget);
            if (dirHandle.IsInvalid)
            {
                return false;
            }

            if (!GetFileInformationByHandle(dirHandle, out var dirInfo)
                || (dirInfo.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) != 0
                || (dirInfo.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) == 0)
            {
                return false;
            }

            if (fullRoot is not null)
            {
                string? finalTarget = TryGetFinalPath(dirHandle);
                using var rootHandle = OpenDirectoryHandleNoFollow(fullRoot);
                if (rootHandle.IsInvalid
                    || !GetFileInformationByHandle(rootHandle, out var postRootInfo)
                    || (postRootInfo.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) != 0
                    || (postRootInfo.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) == 0)
                {
                    return false;
                }

                string? finalRoot = TryGetFinalPath(rootHandle);
                if (finalTarget is null || finalRoot is null || !IsSameOrChildPath(finalTarget, finalRoot))
                {
                    return false;
                }
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Verifies that a file's parent directory chain and (if it exists) the file itself
    /// are free of NTFS reparse points and stay within <paramref name="trustedRoot"/>.
    /// </summary>
    public static bool IsSafeFilePath(string filePath, string? trustedRoot = null, bool mustExist = false)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return false;

        try
        {
            string fullFile = Path.GetFullPath(filePath);
            string? parentDir = Path.GetDirectoryName(fullFile);
            if (string.IsNullOrEmpty(parentDir)) return false;

            if (!EnsureSafeDirectory(parentDir, trustedRoot, createIfMissing: false))
            {
                return false;
            }

            if (TryGetAttributes(fullFile, out uint attrs, out int err))
            {
                if ((attrs & FILE_ATTRIBUTE_REPARSE_POINT) != 0)
                {
                    return false;
                }
                if ((attrs & FILE_ATTRIBUTE_DIRECTORY) != 0)
                {
                    return false;
                }
                return true;
            }

            if (err is ERROR_FILE_NOT_FOUND or ERROR_PATH_NOT_FOUND)
            {
                return !mustExist;
            }

            return false;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Safely appends UTF-8 text to <paramref name="filePath"/> after checking the directory chain
    /// and opening the target with FILE_FLAG_OPEN_REPARSE_POINT so junctions/symlinks are never followed.
    /// </summary>
    public static bool TryAppendTextLineSafe(string filePath, string content, string? trustedRoot = null)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return false;

        try
        {
            string fullFile = Path.GetFullPath(filePath);
            string? parentDir = Path.GetDirectoryName(fullFile);
            if (string.IsNullOrEmpty(parentDir)) return false;

            if (!EnsureSafeDirectory(parentDir, trustedRoot, createIfMissing: true))
            {
                return false;
            }

            if (TryGetAttributes(fullFile, out uint preAttrs, out int preErr))
            {
                if ((preAttrs & FILE_ATTRIBUTE_REPARSE_POINT) != 0
                    || (preAttrs & FILE_ATTRIBUTE_DIRECTORY) != 0)
                {
                    return false;
                }
            }
            else if (preErr is not (ERROR_FILE_NOT_FOUND or ERROR_PATH_NOT_FOUND))
            {
                return false;
            }

            using var handle = CreateFileW(
                fullFile,
                FILE_APPEND_DATA,
                FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                IntPtr.Zero,
                OPEN_ALWAYS,
                FILE_ATTRIBUTE_NORMAL | FILE_FLAG_OPEN_REPARSE_POINT,
                IntPtr.Zero);

            if (handle.IsInvalid)
            {
                return false;
            }

            if (!GetFileInformationByHandle(handle, out var info)
                || (info.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) != 0
                || (info.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) != 0)
            {
                return false;
            }

            using var dirHandle = OpenDirectoryHandleNoFollow(parentDir);
            string? finalFile = TryGetFinalPath(handle);
            string? finalParent = dirHandle.IsInvalid ? null : TryGetFinalPath(dirHandle);
            if (finalFile is null || finalParent is null || !IsStrictChildPath(finalFile, finalParent))
            {
                return false;
            }

            byte[] bytes = Encoding.UTF8.GetBytes(content);
            using var fs = new FileStream(handle, FileAccess.Write, bufferSize: 4096, isAsync: false);
            fs.Write(bytes, 0, bytes.Length);
            fs.Flush();
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryGetAttributes(string path, out uint attrs, out int win32Error)
    {
        attrs = GetFileAttributesW(path);
        if (attrs != INVALID_FILE_ATTRIBUTES)
        {
            win32Error = 0;
            return true;
        }
        win32Error = Marshal.GetLastWin32Error();
        return false;
    }

    private static SafeFileHandle OpenDirectoryHandleNoFollow(string dirPath)
        => CreateFileW(
            dirPath,
            0,
            FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
            IntPtr.Zero,
            OPEN_EXISTING,
            FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT,
            IntPtr.Zero);

    private static string? TryGetFinalPath(SafeFileHandle handle)
    {
        uint needed = GetFinalPathNameByHandleW(handle, null, 0, FILE_NAME_NORMALIZED);
        if (needed == 0 || needed > 32768) return null;

        var buf = new char[needed];
        uint written = GetFinalPathNameByHandleW(handle, buf, (uint)buf.Length, FILE_NAME_NORMALIZED);
        if (written == 0 || written >= buf.Length) return null;

        return new string(buf, 0, (int)written).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    private static List<string> CollectSegmentsTopDown(string fullTarget, string? boundary)
    {
        var list = new List<string>();
        string? cur = fullTarget;
        while (!string.IsNullOrEmpty(cur))
        {
            string normalized = NormalizeDirectoryPath(cur);
            if (!string.IsNullOrEmpty(boundary)
                && string.Equals(normalized, boundary, StringComparison.OrdinalIgnoreCase))
            {
                break;
            }

            list.Add(normalized);
            string? parent = Path.GetDirectoryName(normalized);
            if (string.IsNullOrEmpty(parent)
                || string.Equals(parent, normalized, StringComparison.OrdinalIgnoreCase))
            {
                break;
            }
            cur = parent;
        }

        list.Reverse();
        return list;
    }

    private static string NormalizeDirectoryPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return string.Empty;
        string full = Path.GetFullPath(path);
        string? root = Path.GetPathRoot(full);
        if (!string.IsNullOrEmpty(root) && string.Equals(full, root, StringComparison.OrdinalIgnoreCase))
        {
            return full;
        }
        return full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    private static bool IsSameOrChildPath(string candidate, string root)
    {
        string c = candidate.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string r = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.Equals(c, r, StringComparison.OrdinalIgnoreCase)) return true;
        return c.Length > r.Length
            && c.StartsWith(r, StringComparison.OrdinalIgnoreCase)
            && (c[r.Length] == Path.DirectorySeparatorChar || c[r.Length] == Path.AltDirectorySeparatorChar);
    }

    private static bool IsStrictChildPath(string candidate, string root)
    {
        string c = candidate.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string r = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return c.Length > r.Length
            && c.StartsWith(r, StringComparison.OrdinalIgnoreCase)
            && (c[r.Length] == Path.DirectorySeparatorChar || c[r.Length] == Path.AltDirectorySeparatorChar);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FILETIME
    {
        public uint dwLowDateTime;
        public uint dwHighDateTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BY_HANDLE_FILE_INFORMATION
    {
        public uint dwFileAttributes;
        public FILETIME ftCreationTime;
        public FILETIME ftLastAccessTime;
        public FILETIME ftLastWriteTime;
        public uint dwVolumeSerialNumber;
        public uint nFileSizeHigh;
        public uint nFileSizeLow;
        public uint nNumberOfLinks;
        public uint nFileIndexHigh;
        public uint nFileIndexLow;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFileAttributesW(string lpFileName);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(
        SafeFileHandle hFile,
        out BY_HANDLE_FILE_INFORMATION lpFileInformation);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(
        SafeFileHandle hFile,
        [Out] char[]? lpszFilePath,
        uint cchFilePath,
        uint dwFlags);
}
