using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace SysinternalsHub.Models;

public enum AppThemePreference
{
    Default,
    Light,
    Dark
}

public enum AppBackdropPreference
{
    MicaAlt,
    Mica,
    Acrylic
}

public sealed class HubSettings
{
    public string Theme { get; set; } = nameof(AppThemePreference.Default);
    public string Backdrop { get; set; } = nameof(AppBackdropPreference.MicaAlt);
    public bool AutoAcceptEula { get; set; } = true;
    public bool DefaultRunElevated { get; set; } = false;
    public bool PreferWindowsTerminal { get; set; } = true;
    public bool MinimizeToTray { get; set; } = false;
    public string CustomToolsDirectory { get; set; } = string.Empty;

    [JsonIgnore]
    public AppThemePreference ThemePreference
    {
        get => ParseThemePreference(Theme);
        set => Theme = value.ToString();
    }

    [JsonIgnore]
    public AppBackdropPreference BackdropPreference
    {
        get => ParseBackdropPreference(Backdrop);
        set => Backdrop = value.ToString();
    }

    public static AppThemePreference ParseThemePreference(string? value)
        => TryParseThemePreference(value, out var parsed) ? parsed : AppThemePreference.Default;

    public static bool TryParseThemePreference(string? value, out AppThemePreference parsed)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            string trimmed = value.Trim();
            if (Enum.TryParse<AppThemePreference>(trimmed, ignoreCase: true, out var candidate) &&
                Enum.IsDefined(candidate) &&
                string.Equals(trimmed, candidate.ToString(), StringComparison.OrdinalIgnoreCase))
            {
                parsed = candidate;
                return true;
            }
        }

        parsed = AppThemePreference.Default;
        return false;
    }

    public static AppBackdropPreference ParseBackdropPreference(string? value)
        => TryParseBackdropPreference(value, out var parsed) ? parsed : AppBackdropPreference.MicaAlt;

    public static bool TryParseBackdropPreference(string? value, out AppBackdropPreference parsed)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            string trimmed = value.Trim();
            if (Enum.TryParse<AppBackdropPreference>(trimmed, ignoreCase: true, out var candidate) &&
                Enum.IsDefined(candidate) &&
                string.Equals(trimmed, candidate.ToString(), StringComparison.OrdinalIgnoreCase))
            {
                parsed = candidate;
                return true;
            }
        }

        parsed = AppBackdropPreference.MicaAlt;
        return false;
    }

    public List<string> PinnedToolIds { get; set; } = new()
    {
        "procexp",
        "Procmon",
        "Autoruns",
        "tcpview",
        "RAMMap",
        "ZoomIt",
        "vmmap",
        "Winobj"
    };

    public List<string> RecentToolIds { get; set; } = new();
}
