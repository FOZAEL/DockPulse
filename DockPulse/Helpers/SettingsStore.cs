using System;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DockPulse.Helpers;

/// <summary>
/// Thread-safe store for all DockPulse settings and user lists in a single <c>%USERPROFILE%\.dockpulse\settings.json</c> file,
/// with one top-level object section per band (<c>aiUsage</c>, <c>anime</c>, <c>calendar</c>, <c>football</c>,
/// <c>pcDisks</c>, <c>pomodoro</c>, <c>prayer</c>, <c>today</c>, <c>wireless</c>, <c>workingFolder</c>).
/// Stored outside the MSIX package container so uninstalling or reinstalling preserves user data.
/// Uses <see cref="JsonNode"/> exclusively so it stays AOT and trim safe.
/// </summary>
internal static class SettingsStore
{
    private const string SettingsFileName = "settings.json";
    private static readonly object Lock = new();
    private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };

    private static bool _loaded;
    private static bool _fileCorrupt;
    private static JsonObject _root = new();

    public static string FilePath => DockPulseHelpers.GetSettingsFilePath(SettingsFileName);

    /// <summary>
    /// Returns a deep copy of the named section, or <c>null</c> if the section is missing
    /// or <c>settings.json</c> is corrupt or unreadable.
    /// </summary>
    public static JsonObject? GetSection(string name)
    {
        lock (Lock)
        {
            EnsureLoadedLocked();
            if (_root.TryGetPropertyValue(name, out JsonNode? node) && node is JsonObject obj)
            {
                return (JsonObject)obj.DeepClone();
            }

            return null;
        }
    }

    /// <summary>
    /// Returns <c>true</c> when <paramref name="name"/> is absent from a healthy (or not yet created)
    /// <c>settings.json</c>, so the caller may migrate from its legacy <c>.cfg</c> file.
    /// Returns <c>false</c> when the file is corrupt/unreadable so a corrupt file is never overwritten
    /// until a setting actually changes.
    /// </summary>
    public static bool CanMigrateSection(string name)
    {
        lock (Lock)
        {
            EnsureLoadedLocked();
            return !_fileCorrupt && !_root.ContainsKey(name);
        }
    }

    /// <summary>
    /// Updates the named section and writes <c>settings.json</c> atomically via a temporary file.
    /// </summary>
    public static void SetSection(string name, JsonObject value)
    {
        lock (Lock)
        {
            EnsureLoadedLocked();
            _root[name] = value.DeepClone();
            WriteLocked();
        }
    }

    public static bool TryGetString(JsonObject obj, string key, out string value)
    {
        value = string.Empty;
        if (!obj.TryGetPropertyValue(key, out JsonNode? node) || node is not JsonValue jsonValue)
        {
            return false;
        }

        if (jsonValue.TryGetValue(out string? s) && s is not null)
        {
            value = s;
            return true;
        }

        return false;
    }

    public static bool TryGetInt(JsonObject obj, string key, out int value)
    {
        value = 0;
        if (!obj.TryGetPropertyValue(key, out JsonNode? node) || node is not JsonValue jsonValue)
        {
            return false;
        }

        if (jsonValue.TryGetValue(out int i))
        {
            value = i;
            return true;
        }

        if (jsonValue.TryGetValue(out string? s) &&
            int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out value))
        {
            return true;
        }

        return false;
    }

    public static bool TryGetBool(JsonObject obj, string key, out bool value)
    {
        value = false;
        if (!obj.TryGetPropertyValue(key, out JsonNode? node) || node is not JsonValue jsonValue)
        {
            return false;
        }

        if (jsonValue.TryGetValue(out bool b))
        {
            value = b;
            return true;
        }

        if (jsonValue.TryGetValue(out string? s) && bool.TryParse(s, out value))
        {
            return true;
        }

        return false;
    }

    private static void EnsureLoadedLocked()
    {
        if (_loaded)
        {
            return;
        }

        _loaded = true;
        try
        {
            string path = FilePath;
            if (!File.Exists(path))
            {
                _root = new JsonObject();
                _fileCorrupt = false;
                return;
            }

            string json = File.ReadAllText(path);
            if (JsonNode.Parse(json) is JsonObject parsed)
            {
                _root = parsed;
                _fileCorrupt = false;
                return;
            }

            // Valid JSON but not a root object: treat as corrupt and avoid overwriting on load
            _root = new JsonObject();
            _fileCorrupt = true;
        }
        catch
        {
            // Corrupt JSON or unreadable file: fall back to defaults without touching the file
            _root = new JsonObject();
            _fileCorrupt = true;
        }
    }

    private static void WriteLocked()
    {
        string? tmpPath = null;
        try
        {
            string path = FilePath;
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            tmpPath = path + ".tmp";
            string json = _root.ToJsonString(WriteOptions);
            File.WriteAllText(tmpPath, json);
            File.Move(tmpPath, path, overwrite: true);
            _fileCorrupt = false;
        }
        catch
        {
            if (tmpPath is not null)
            {
                try
                {
                    if (File.Exists(tmpPath))
                    {
                        File.Delete(tmpPath);
                    }
                }
                catch
                {
                    // Ignore temp file cleanup errors
                }
            }
        }
    }
}
