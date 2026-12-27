using System.Collections.Generic;

namespace SysinternalsHub.Models;

public enum SysinternalsCategory
{
    Process,
    FileAndDisk,
    Networking,
    Security,
    SystemInfo,
    Miscellaneous
}

public sealed record CategoryMeta(
    SysinternalsCategory Category,
    string Key,
    string DisplayName,
    string ShortName,
    string Description,
    string Glyph)
{
    public static readonly IReadOnlyList<CategoryMeta> All = new List<CategoryMeta>
    {
        new(
            SysinternalsCategory.Process,
            "process",
            "Process Utilities",
            "Process",
            "Inspect running processes, threads, DLLs, handles, memory maps, and remote execution.",
            "\uE950"),
        new(
            SysinternalsCategory.FileAndDisk,
            "filedisk",
            "File & Disk Utilities",
            "File & Disk",
            "Analyze NTFS volumes, streams, junctions, disk activity, fragmentation, and secure deletion.",
            "\uEDA2"),
        new(
            SysinternalsCategory.Networking,
            "networking",
            "Networking Utilities",
            "Networking",
            "Monitor TCP/UDP endpoints, latency, Active Directory, SMB shares, and remote desktops.",
            "\uE774"),
        new(
            SysinternalsCategory.Security,
            "security",
            "Security Utilities",
            "Security",
            "Audit ACL permissions, startup persistence, digital signatures, logon sessions, and Sysmon.",
            "\uE72E"),
        new(
            SysinternalsCategory.SystemInfo,
            "sysinfo",
            "System Information",
            "System Info",
            "Explore hardware topology, physical memory, kernel object namespaces, timers, and registry.",
            "\uE946"),
        new(
            SysinternalsCategory.Miscellaneous,
            "misc",
            "Miscellaneous",
            "Miscellaneous",
            "Presentation zoom, debug monitors, virtual desktops, kernel crash diagnostics, and stress testing.",
            "\uE74C"),
    };

    public static CategoryMeta For(SysinternalsCategory cat)
    {
        foreach (var item in All)
        {
            if (item.Category == cat) return item;
        }
        return All[^1];
    }
}
