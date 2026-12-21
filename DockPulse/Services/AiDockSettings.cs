using System;
using System.IO;
using System.Text.Json.Nodes;
using DockPulse.Helpers;
using Microsoft.CommandPalette.Extensions.Toolkit;

namespace DockPulse.Services;

public sealed record AiDockDisplay(
    string Mode,
    string ChoiceLabel,
    string? ProviderId,
    IconInfo Icon,
    string Title,
    string Subtitle);

/// <summary>
/// Persists the AI Usage Dock display choice (<c>dockMode</c>) and Compare Providers window selection
/// (<c>compareWindow</c>: <c>"5h"</c> or <c>"weekly"</c>) in the <c>aiUsage</c> section of <c>settings.json</c>.
/// </summary>
public sealed class AiDockSettings
{
    public const string AutoMode = "auto";
    public const string AutoLabel = "Tightest limit (auto)";
    public const string CursorUrl = "https://cursor.com/dashboard?tab=usage";

    private const string SectionName = "aiUsage";

    private readonly object _lock = new();
    private string _dockMode;
    private bool _showWeeklyCompare;

    public AiDockSettings()
    {
        (_dockMode, _showWeeklyCompare) = LoadSettings();
    }

    public event Action? Changed;

    public event Action? CompareWindowChanged;

    public string DockMode
    {
        get
        {
            lock (_lock)
            {
                return _dockMode;
            }
        }
    }

    public bool ShowWeeklyCompare
    {
        get
        {
            lock (_lock)
            {
                return _showWeeklyCompare;
            }
        }
    }

    public void SetDockMode(string? mode)
    {
        string normalized = NormalizeMode(mode);
        bool changed;
        lock (_lock)
        {
            changed = !string.Equals(_dockMode, normalized, StringComparison.Ordinal);
            _dockMode = normalized;
            SettingsStore.SetSection(SectionName, BuildSection(_dockMode, _showWeeklyCompare));
        }

        if (changed)
        {
            RaiseEvent(Changed);
        }
    }

    public void SetShowWeeklyCompare(bool weekly)
    {
        bool changed;
        lock (_lock)
        {
            changed = _showWeeklyCompare != weekly;
            _showWeeklyCompare = weekly;
            SettingsStore.SetSection(SectionName, BuildSection(_dockMode, _showWeeklyCompare));
        }

        if (changed)
        {
            RaiseEvent(CompareWindowChanged);
        }
    }

    public static AiDockDisplay ResolveDockDisplay(AiUsageSnapshot snapshot, string mode, DateTimeOffset nowUtc)
    {
        string normalized = NormalizeMode(mode);

        if (!string.Equals(normalized, AutoMode, StringComparison.Ordinal))
        {
            AiProviderUsage? chosen = null;
            foreach (var p in snapshot.Providers)
            {
                if (string.Equals(p.Id, normalized, StringComparison.OrdinalIgnoreCase))
                {
                    chosen = p;
                    break;
                }
            }

            if (chosen is not null)
            {
                if (!chosen.HasData || (chosen.FiveHour is null && chosen.Weekly is null))
                {
                    return new AiDockDisplay(
                        Mode: chosen.Id,
                        ChoiceLabel: chosen.Name,
                        ProviderId: chosen.Id,
                        Icon: AiLogos.GetIcon(chosen.Id),
                        Title: chosen.Name,
                        Subtitle: "No data");
                }

                // If the pinned provider hit 0% in 5h or Weekly, show the next lowest usable (> 0%) provider on the Dock
                if (AiUsageService.IsExhausted(chosen) &&
                    snapshot.Tightest is { RemainingPercent: > 0 } fallback)
                {
                    string fallbackSubtitle = string.Equals(fallback.ResetShort, "Reset", StringComparison.Ordinal)
                        ? $"{fallback.WindowShort} • Reset"
                        : $"{fallback.WindowShort} • resets {fallback.ResetShort}";

                    return new AiDockDisplay(
                        Mode: chosen.Id,
                        ChoiceLabel: chosen.Name,
                        ProviderId: fallback.ProviderId,
                        Icon: AiLogos.GetIcon(fallback.ProviderId),
                        Title: $"{fallback.ProviderName} {fallback.RemainingPercent}%",
                        Subtitle: fallbackSubtitle);
                }

                AiLimitWindow window = (chosen.FiveHour, chosen.Weekly) switch
                {
                    ({ } fh, { } wk) => wk.RemainingPercent < fh.RemainingPercent ? wk : fh,
                    ({ } fh, null) => fh,
                    (null, { } wk) => wk,
                    _ => throw new InvalidOperationException(),
                };

                string reset = window.FormatResetShort(nowUtc);
                string subtitle = string.Equals(reset, "Reset", StringComparison.Ordinal)
                    ? $"{window.WindowShort} • Reset"
                    : $"{window.WindowShort} • resets {reset}";

                return new AiDockDisplay(
                    Mode: chosen.Id,
                    ChoiceLabel: chosen.Name,
                    ProviderId: chosen.Id,
                    Icon: AiLogos.GetIcon(chosen.Id),
                    Title: $"{chosen.Name} {window.RemainingPercent}%",
                    Subtitle: subtitle);
            }
        }

        if (snapshot.Tightest is null)
        {
            return new AiDockDisplay(
                Mode: AutoMode,
                ChoiceLabel: AutoLabel,
                ProviderId: null,
                Icon: new IconInfo("\uE99A"),
                Title: "AI Usage",
                Subtitle: "No data");
        }

        var tight = snapshot.Tightest;
        string tightSubtitle = string.Equals(tight.ResetShort, "Reset", StringComparison.Ordinal)
            ? $"{tight.WindowShort} • Reset"
            : $"{tight.WindowShort} • resets {tight.ResetShort}";

        return new AiDockDisplay(
            Mode: AutoMode,
            ChoiceLabel: AutoLabel,
            ProviderId: tight.ProviderId,
            Icon: AiLogos.GetIcon(tight.ProviderId),
            Title: $"{tight.ProviderName} {tight.RemainingPercent}%",
            Subtitle: tightSubtitle);
    }

    private static string NormalizeMode(string? raw) =>
        (raw ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "claude" => "claude",
            "antigravity" => "antigravity",
            "codex" => "codex",
            _ => AutoMode,
        };

    private static JsonObject BuildSection(string mode, bool showWeeklyCompare) => new()
    {
        ["dockMode"] = mode,
        ["compareWindow"] = showWeeklyCompare ? "weekly" : "5h",
    };

    private static (string DockMode, bool ShowWeeklyCompare) LoadSettings()
    {
        JsonObject? section = SettingsStore.GetSection(SectionName);
        if (section is not null)
        {
            string mode = SettingsStore.TryGetString(section, "dockMode", out string value)
                ? NormalizeMode(value)
                : AutoMode;
            bool weekly = SettingsStore.TryGetString(section, "compareWindow", out string window) &&
                          (string.Equals(window.Trim(), "weekly", StringComparison.OrdinalIgnoreCase) ||
                           string.Equals(window.Trim(), "week", StringComparison.OrdinalIgnoreCase));
            return (mode, weekly);
        }

        if (!SettingsStore.CanMigrateSection(SectionName))
        {
            return (AutoMode, false);
        }

        try
        {
            string legacyPath = DockPulseHelpers.GetSettingsFilePath("aiusage.cfg");
            if (!File.Exists(legacyPath))
            {
                return (AutoMode, false);
            }

            string migrated = AutoMode;
            foreach (string line in File.ReadAllLines(legacyPath))
            {
                if (line.StartsWith("dock=", StringComparison.OrdinalIgnoreCase))
                {
                    migrated = NormalizeMode(line["dock=".Length..]);
                    break;
                }
            }

            SettingsStore.SetSection(SectionName, BuildSection(migrated, false));
            return (migrated, false);
        }
        catch
        {
            // Fall back to default auto mode
        }

        return (AutoMode, false);
    }

    private static void RaiseEvent(Action? handler)
    {
        try
        {
            handler?.Invoke();
        }
        catch
        {
            // Ignore subscriber errors
        }
    }
}
