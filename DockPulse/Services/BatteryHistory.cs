using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json.Nodes;

namespace DockPulse.Services;

/// <summary>What the history card shows for one device. Points and charging times are in hours before now, oldest first.</summary>
/// <param name="Runs">Stretches in which the device was seen without a gap; the last one ends now.</param>
/// <param name="Charging">Times on a charger.</param>
/// <param name="DrainText">How fast the battery drains, or why there is no estimate.</param>
/// <param name="TimeLeftText">Estimated use left, or empty.</param>
internal sealed record BatteryChart(
    IReadOnlyList<IReadOnlyList<(double HoursAgo, int Percent)>> Runs,
    IReadOnlyList<(double From, double To)> Charging,
    string DrainText,
    string TimeLeftText);

/// <summary>
/// Remembers the battery levels of the last 24 hours in <c>%USERPROFILE%\.dockpulse\battery-history.json</c>.
/// Equal readings in a row are kept as one entry, so a day takes a few kilobytes. The file stays on this PC.
/// </summary>
internal sealed class BatteryHistory
{
    public const double Hours = 24;

    // Batteries are read every minute; a longer silence means the device or the PC was off
    private static readonly TimeSpan MaxGap = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan SaveInterval = TimeSpan.FromMinutes(5);

    // Readings can wobble a little; a bigger rise means the device was charged
    private const int Wobble = 2;

    // Xbox controllers and some headsets only report a few levels
    private const int BigStep = 5;

    private const double MinHours = 1;
    private const int MinDrop = 3;

    private readonly record struct Entry(DateTimeOffset From, DateTimeOffset To, int Percent, bool Charging);

    private sealed class DeviceLog
    {
        public bool Precise { get; set; }

        public List<Entry> Entries { get; } = [];
    }

    private readonly object _lock = new();
    private readonly Func<string> _resolvePath;
    private Dictionary<string, DeviceLog>? _devices;
    private DateTimeOffset _savedAt = DateTimeOffset.MinValue;

    public BatteryHistory(Func<string> resolvePath) => _resolvePath = resolvePath;

    public void Record(IReadOnlyList<WirelessDeviceBattery> readings, DateTimeOffset nowUtc)
    {
        lock (_lock)
        {
            var devices = _devices ??= Load();
            bool changed = false;
            foreach (var reading in readings)
            {
                if (!devices.TryGetValue(reading.Id, out var log))
                {
                    devices[reading.Id] = log = new DeviceLog();
                }

                // Windows also reports a rounded level for AirPods. Mixing it with the exact one would draw jumps.
                bool precise = reading.ConnectionType == WirelessBatteryService.AppleBleConnection;
                if (log.Precise && !precise)
                {
                    continue;
                }

                if (precise && !log.Precise)
                {
                    log.Precise = true;
                    log.Entries.Clear();
                }

                changed |= Append(log.Entries, reading, nowUtc);
            }

            foreach (var (id, log) in devices)
            {
                log.Entries.RemoveAll(e => (nowUtc - e.To).TotalHours > Hours);
                if (log.Entries.Count == 0)
                {
                    devices.Remove(id);
                }
            }

            if (changed || (nowUtc - _savedAt).Duration() >= SaveInterval)
            {
                Save(devices, nowUtc);
            }
        }
    }

    /// <summary>Writes the newest readings to disk, for when DockPulse closes.</summary>
    public void Flush()
    {
        lock (_lock)
        {
            if (_devices is not null)
            {
                Save(_devices, DateTimeOffset.UtcNow);
            }
        }
    }

    public BatteryChart GetChart(WirelessDeviceBattery device, DateTimeOffset nowUtc)
    {
        Entry[] entries;
        lock (_lock)
        {
            entries = (_devices ??= Load()).TryGetValue(device.Id, out var log) ? [.. log.Entries] : [];
        }

        // The reading on screen always ends the line, also when it isn't recorded
        var current = new List<Entry>(entries);
        Append(current, device, nowUtc);

        var runs = new List<IReadOnlyList<(double, int)>>();
        var charging = new List<(double, double)>();
        foreach (var (first, last) in SplitRuns(current))
        {
            AddRun(current, first, last, nowUtc, runs, charging);
        }

        var (drain, left) = Estimate(device, current);
        return new BatteryChart(runs, charging, drain, left);
    }

    /// <returns>True when the level or the charging state is new.</returns>
    private static bool Append(List<Entry> entries, WirelessDeviceBattery reading, DateTimeOffset nowUtc)
    {
        // The clock was set back: drop what now lies in the future
        entries.RemoveAll(e => e.From > nowUtc);
        if (entries.Count > 0)
        {
            var last = entries[^1];
            if (last.To > nowUtc)
            {
                entries[^1] = last = last with { To = nowUtc };
            }

            if (last.Percent == reading.BatteryPercent && last.Charging == reading.IsWiredOrCharging && nowUtc - last.To <= MaxGap)
            {
                entries[^1] = last with { To = nowUtc };
                return false;
            }
        }

        entries.Add(new Entry(nowUtc, nowUtc, reading.BatteryPercent, reading.IsWiredOrCharging));
        return true;
    }

    private static IEnumerable<(int First, int Last)> SplitRuns(List<Entry> entries, int start = 0)
    {
        for (int first = start; first < entries.Count;)
        {
            int last = first;
            while (last + 1 < entries.Count && entries[last + 1].From - entries[last].To <= MaxGap)
            {
                last++;
            }

            yield return (first, last);
            first = last + 1;
        }
    }

    private static void AddRun(
        List<Entry> entries,
        int first,
        int last,
        DateTimeOffset nowUtc,
        List<IReadOnlyList<(double, int)>> runs,
        List<(double, double)> charging)
    {
        double Ago(DateTimeOffset time) => (nowUtc - time).TotalHours;

        // One point where each level starts, and one at the end
        var points = new List<(double Ago, int Percent)>();
        for (int i = first; i <= last; i++)
        {
            points.Add((Ago(entries[i].From), entries[i].Percent));
        }

        if (entries[last].To > entries[last].From)
        {
            points.Add((Ago(entries[last].To), entries[last].Percent));
        }

        // Cut the line at the left edge of the chart
        while (points.Count > 1 && points[1].Ago >= Hours)
        {
            points.RemoveAt(0);
        }

        if (points[0].Ago > Hours)
        {
            if (points.Count == 1)
            {
                return;
            }

            var (a, b) = (points[0], points[1]);
            double t = (a.Ago - Hours) / (a.Ago - b.Ago);
            points[0] = (Hours, (int)Math.Round(a.Percent + ((b.Percent - a.Percent) * t)));
        }

        runs.Add(points);

        for (int i = first; i <= last; i++)
        {
            if (!entries[i].Charging)
            {
                continue;
            }

            int end = i;
            while (end < last && entries[end + 1].Charging)
            {
                end++;
            }

            double from = Math.Min(Hours, Ago(entries[i].From));
            double to = Ago(end < last ? entries[end + 1].From : entries[end].To);
            if (to < from)
            {
                charging.Add((from, to));
            }

            i = end;
        }
    }

    /// <summary>Drain since the last charge. Only time in which the device was seen counts, and only what it used in that time.</summary>
    private static (string Drain, string Left) Estimate(WirelessDeviceBattery device, List<Entry> entries)
    {
        if (device.IsWiredOrCharging)
        {
            return ("CHARGING NOW", string.Empty);
        }

        int start = entries.Count, highest = device.BatteryPercent;
        while (start > 0 && !entries[start - 1].Charging && entries[start - 1].Percent >= highest - Wobble)
        {
            start--;
            highest = Math.Max(highest, entries[start].Percent);
        }

        double hours = 0;
        int drop = 0;
        foreach (var (first, last) in SplitRuns(entries, start))
        {
            // With big steps, the first level says little: the battery may have been about to leave it
            int from = first < last && entries[first].Percent - entries[first + 1].Percent > BigStep ? first + 1 : first;
            hours += (entries[last].To - entries[from].From).TotalHours;
            drop += Math.Max(0, entries[from].Percent - entries[last].Percent);
        }

        if (hours < MinHours || drop < MinDrop)
        {
            return ("NOT ENOUGH HISTORY YET TO ESTIMATE TIME LEFT", string.Empty);
        }

        var inv = CultureInfo.InvariantCulture;
        double rate = drop / hours, left = device.BatteryPercent / rate;
        string rateText = rate < 1 ? rate.ToString("0.0", inv) : Round(rate).ToString(inv);
        return (
            $"USES ABOUT {rateText}% PER HOUR",
            left >= 48
                ? string.Create(inv, $"ABOUT {Round(left / 24)} DAYS OF USE LEFT")
                : string.Create(inv, $"ABOUT {Math.Max(1, Round(left))}H OF USE LEFT"));
    }

    private static int Round(double value) => (int)Math.Round(value, MidpointRounding.AwayFromZero);

    private Dictionary<string, DeviceLog> Load()
    {
        var devices = new Dictionary<string, DeviceLog>(StringComparer.OrdinalIgnoreCase);
        try
        {
            string path = _resolvePath();
            if (!File.Exists(path) || JsonNode.Parse(File.ReadAllText(path)) is not JsonObject root)
            {
                return devices;
            }

            foreach (var (id, node) in root)
            {
                if (node?["levels"] is not JsonArray levels)
                {
                    continue;
                }

                var log = new DeviceLog { Precise = (bool?)node["precise"] ?? false };
                foreach (var level in levels)
                {
                    // [from, to, percent, charging], times in Unix seconds
                    if (level is JsonArray { Count: 4 } values)
                    {
                        log.Entries.Add(new Entry(
                            DateTimeOffset.FromUnixTimeSeconds((long)values[0]!),
                            DateTimeOffset.FromUnixTimeSeconds((long)values[1]!),
                            Math.Clamp((int)values[2]!, 0, 100),
                            (int)values[3]! != 0));
                    }
                }

                devices[id] = log;
            }
        }
        catch
        {
            // Unreadable: start again, it only holds one day
            devices.Clear();
        }

        return devices;
    }

    private void Save(Dictionary<string, DeviceLog> devices, DateTimeOffset nowUtc)
    {
        _savedAt = nowUtc;
        try
        {
            var root = new JsonObject();
            foreach (var (id, log) in devices)
            {
                var levels = new JsonArray();
                foreach (var e in log.Entries)
                {
                    levels.Add((JsonNode)new JsonArray(
                        JsonValue.Create(e.From.ToUnixTimeSeconds()),
                        JsonValue.Create(e.To.ToUnixTimeSeconds()),
                        JsonValue.Create(e.Percent),
                        JsonValue.Create(e.Charging ? 1 : 0)));
                }

                root[id] = new JsonObject { ["precise"] = log.Precise, ["levels"] = levels };
            }

            string path = _resolvePath();
            string temp = path + ".tmp";
            File.WriteAllText(temp, root.ToJsonString());
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Tried again with the next reading
        }
    }
}
