using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.CommandPalette.Extensions;
using Microsoft.CommandPalette.Extensions.Toolkit;
using Windows.Storage.Streams;

namespace DockPulse.Helpers;

internal enum TagTone
{
    Default,
    Accent,
    Ok,
    Warn,
    Danger,
}

internal static class DockPulseHelpers
{
    private static readonly object SettingsDirLock = new();
    private static string? _resolvedSettingsDir;

    /// <summary>
    /// Persistent user-data folder (<c>%USERPROFILE%\.dockpulse</c>) outside the MSIX package container,
    /// so uninstalling or switching between Store and local-test packages never wipes user data.
    /// </summary>
    public static string GetSettingsDirectory()
    {
        lock (SettingsDirLock)
        {
            if (_resolvedSettingsDir is not null)
            {
                return _resolvedSettingsDir;
            }

            string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string? preferred = !string.IsNullOrWhiteSpace(userProfile)
                ? Path.Combine(userProfile, ".dockpulse")
                : null;

            string dir;
            if (preferred is not null)
            {
                try
                {
                    Directory.CreateDirectory(preferred);
                    dir = preferred;
                }
                catch
                {
                    dir = GetLegacySettingsDirectory();
                }
            }
            else
            {
                dir = GetLegacySettingsDirectory();
            }

            MigrateFromLegacyDirectory(dir);
            _resolvedSettingsDir = dir;
            return dir;
        }
    }

    public static string GetSettingsFilePath(string fileName) =>
        Path.Combine(GetSettingsDirectory(), fileName);

    /// <summary>Disposable cache directory for downloaded crests/covers (safe to delete on uninstall).</summary>
    public static string GetCacheDirectory(string subFolder)
    {
        string dir = Path.Combine(GetLegacySettingsDirectory(), subFolder);
        Directory.CreateDirectory(dir);
        return dir;
    }

    public static string GetLegacySettingsDirectory()
    {
        try
        {
            string dir = Utilities.BaseSettingsPath("DockPulse");
            Directory.CreateDirectory(dir);
            return dir;
        }
        catch
        {
            string fallback = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "DockPulse");
            Directory.CreateDirectory(fallback);
            return fallback;
        }
    }

    private static void MigrateFromLegacyDirectory(string targetDir)
    {
        try
        {
            string legacyDir = GetLegacySettingsDirectory();
            if (string.Equals(
                    Path.TrimEndingDirectorySeparator(Path.GetFullPath(legacyDir)),
                    Path.TrimEndingDirectorySeparator(Path.GetFullPath(targetDir)),
                    StringComparison.OrdinalIgnoreCase) ||
                !Directory.Exists(legacyDir))
            {
                return;
            }

            string[] filesToCopy =
            [
                "settings.json",
                "today.json",
                "pomodoro.json",
                "aiusage.cfg",
                "calendar.cfg",
                "football.cfg",
                "prayer.cfg",
                "wireless.cfg",
                "workfolder.cfg",
            ];

            foreach (string file in filesToCopy)
            {
                string src = Path.Combine(legacyDir, file);
                string dst = Path.Combine(targetDir, file);
                if (File.Exists(src) && !File.Exists(dst))
                {
                    File.Copy(src, dst, overwrite: false);
                }
            }
        }
        catch
        {
            // Never fail startup because of best-effort legacy migration
        }
    }

    public static void ShowInlineToast(string message)
    {
        try
        {
            new ToastStatusMessage(message).Show();
        }
        catch
        {
            // Ignore toast errors if host is unavailable
        }
    }

    /// <summary>
    /// Details pane content. In the Dock panel the page column has a fixed width, so a large pane is what makes the
    /// panel wide; in the Command Palette window a large pane would squeeze the list, so there it takes half.
    /// </summary>
    public static Details CreateDetails(string title, string body, bool inDock) => new()
    {
        Title = title,
        Body = body,
        Size = inDock ? ContentSize.Large : ContentSize.Medium,
    };

    /// <summary>
    /// Gives rows without details of their own the nearest ones, so the panel keeps its width while the user
    /// moves through the list.
    /// </summary>
    public static void KeepDetailsOpen(IReadOnlyList<IListItem> items)
    {
        IDetails? nearest = null;
        foreach (var item in items)
        {
            nearest ??= item.Details;
        }

        foreach (var item in items)
        {
            if (item is ListItem { Details: null } row)
            {
                row.Details = nearest;
            }
        }
    }

    public static Tag CreateTag(string text, TagTone tone = TagTone.Default, IconInfo? icon = null)
    {
        Tag tag = tone switch
        {
            TagTone.Accent => new Tag(text)
            {
                Foreground = ColorHelpers.FromRgb(56, 189, 248),
                Background = ColorHelpers.FromArgb(36, 56, 189, 248),
            },
            TagTone.Ok => new Tag(text)
            {
                Foreground = ColorHelpers.FromRgb(52, 211, 153),
                Background = ColorHelpers.FromArgb(36, 16, 185, 129),
            },
            TagTone.Warn => new Tag(text)
            {
                Foreground = ColorHelpers.FromRgb(251, 191, 36),
                Background = ColorHelpers.FromArgb(38, 245, 158, 11),
            },
            TagTone.Danger => new Tag(text)
            {
                Foreground = ColorHelpers.FromRgb(251, 113, 133),
                Background = ColorHelpers.FromArgb(38, 244, 63, 94),
            },
            _ => new Tag(text),
        };

        if (icon is not null)
        {
            tag.Icon = icon;
        }

        return tag;
    }

    public static async Task<(InMemoryRandomAccessStream Stream, IconData IconData)> CreatePngIconDataAsync(byte[] pngBytes)
    {
        var stream = new InMemoryRandomAccessStream();
        using (var writer = new DataWriter(stream.GetOutputStreamAt(0)))
        {
            writer.WriteBytes(pngBytes);
            await writer.StoreAsync();
            await writer.FlushAsync();
            writer.DetachStream();
        }

        stream.Seek(0);
        return (stream, new IconData(RandomAccessStreamReference.CreateFromStream(stream)));
    }

    public static void DisposeStreams(IEnumerable<InMemoryRandomAccessStream> streams)
    {
        foreach (var stream in streams)
        {
            try
            {
                stream.Dispose();
            }
            catch
            {
                // Ignore disposal errors
            }
        }
    }

    public static bool TryReadString(JsonElement root, string name, out string value)
    {
        value = string.Empty;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty(name, out var prop))
        {
            return false;
        }

        switch (prop.ValueKind)
        {
            case JsonValueKind.String:
                value = prop.GetString() ?? string.Empty;
                return true;
            case JsonValueKind.Number:
                value = prop.GetRawText();
                return true;
            case JsonValueKind.True:
                value = "true";
                return true;
            case JsonValueKind.False:
                value = "false";
                return true;
            default:
                return false;
        }
    }

    public static bool TryReadInt(JsonElement root, string name, out int value)
    {
        value = 0;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty(name, out var prop))
        {
            return false;
        }

        if (prop.ValueKind == JsonValueKind.Number)
        {
            if (prop.TryGetInt32(out value))
            {
                return true;
            }

            if (prop.TryGetDouble(out double d) && !double.IsNaN(d) && !double.IsInfinity(d))
            {
                value = (int)Math.Round(d);
                return true;
            }

            return false;
        }

        if (prop.ValueKind == JsonValueKind.String)
        {
            string? raw = prop.GetString();
            if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out value))
            {
                return true;
            }

            if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) &&
                !double.IsNaN(d) && !double.IsInfinity(d))
            {
                value = (int)Math.Round(d);
                return true;
            }
        }

        return false;
    }

    public static bool TryReadBool(JsonElement root, string name, out bool value)
    {
        value = false;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty(name, out var prop))
        {
            return false;
        }

        switch (prop.ValueKind)
        {
            case JsonValueKind.True:
                value = true;
                return true;
            case JsonValueKind.False:
                value = false;
                return true;
            case JsonValueKind.String:
                string? s = prop.GetString();
                if (bool.TryParse(s, out value))
                {
                    return true;
                }

                if (string.Equals(s, "1", StringComparison.Ordinal))
                {
                    value = true;
                    return true;
                }

                if (string.Equals(s, "0", StringComparison.Ordinal))
                {
                    value = false;
                    return true;
                }

                return false;
            default:
                return false;
        }
    }
}
