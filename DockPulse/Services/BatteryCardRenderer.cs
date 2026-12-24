using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace DockPulse.Services;

/// <summary>
/// The Wireless Devices page's cards: a ring for every battery, and the last 24 hours of one device.
/// Same dark palette and bitmap labels as the other cards. <see cref="PcCardRenderer"/> shares its look.
/// </summary>
internal static class BatteryCardRenderer
{
    internal const int Width = 446;
    internal const int Height = 232;
    internal const int Pad = 18;

    private const int RingsPerRow = 5;
    private const int RingRowHeight = 134;
    private const int RingRadius = 31;

    private const int ChartX = 52;
    private const int ChartY = 62;
    private const int ChartWidth = 376;
    private const int ChartHeight = 104;

    private static readonly (byte R, byte G, byte B) Card = (28, 32, 40);
    private static readonly (byte R, byte G, byte B) Border = (52, 59, 74);
    internal static readonly (byte R, byte G, byte B) Grid = (44, 50, 64);
    internal static readonly (byte R, byte G, byte B) Axis = (68, 76, 94);
    internal static readonly (byte R, byte G, byte B) Track = (36, 41, 52);
    internal static readonly (byte R, byte G, byte B) TextPrimary = (241, 245, 249);
    internal static readonly (byte R, byte G, byte B) TextSecondary = (156, 168, 188);
    internal static readonly (byte R, byte G, byte B) Line = (56, 189, 248);
    internal static readonly (byte R, byte G, byte B) Green = (52, 211, 153);
    internal static readonly (byte R, byte G, byte B) Amber = (251, 191, 36);
    internal static readonly (byte R, byte G, byte B) Red = (251, 113, 133);

    private sealed record Ring(string Label, int Percent, bool Charging, string? Glyph);

    /// <param name="devices">At least one device, lowest battery first.</param>
    public static byte[] RenderRingsPng(IReadOnlyList<WirelessDeviceBattery> devices)
    {
        // AirPods keep their rings together, so a device never breaks across two rows
        var rows = new List<List<(string Name, List<Ring> Rings)>> { new() };
        foreach (var device in devices)
        {
            var rings = GetRings(device, devices);
            int used = rows[^1].Sum(d => d.Rings.Count);
            if (used > 0 && used + rings.Count > RingsPerRow)
            {
                rows.Add([]);
            }

            rows[^1].Add((device.Name, rings));
        }

        var c = StartCard(Height + ((rows.Count - 1) * RingRowHeight));
        c.DrawPixelText("BATTERIES", Pad, 14, 2, TextPrimary);
        c.DrawPixelText(LowestText(devices[0]), Pad, 34, 1, TextSecondary);

        for (int row = 0; row < rows.Count; row++)
        {
            int count = rows[row].Sum(d => d.Rings.Count);
            float cell = Math.Min(104, (Width - (Pad * 2)) / (float)count);
            float x = (Width - (cell * count)) / 2;
            int cy = 107 + (row * RingRowHeight);
            foreach (var (name, rings) in rows[row])
            {
                float left = x;
                foreach (var ring in rings)
                {
                    DrawRing(c, ring, x + (cell / 2), cy, cell);
                    x += cell;
                }

                if (rings.Count > 1)
                {
                    c.FillRect(left + 8, cy + 85, x - left - 16, 1, Border.R, Border.G, Border.B, 1f);
                    DrawCentered(c, Fit(c, name, 11, x - left - 16), (left + x) / 2, cy + 98, 11, 400, TextSecondary);
                }
            }
        }

        return c.EncodePng();
    }

    public static byte[] RenderHistoryPng(WirelessDeviceBattery device, BatteryChart chart, DateTimeOffset now)
    {
        var inv = CultureInfo.InvariantCulture;
        var c = StartCard(Height);
        c.DrawPixelText("BATTERY HISTORY", Pad, 14, 2, TextPrimary);
        c.DrawPixelText("LAST 24 HOURS", Pad, 34, 1, TextSecondary);
        var level = LevelColor(device.BatteryPercent, device.IsWiredOrCharging);
        c.DrawTextRight(string.Create(inv, $"{device.BatteryPercent}%"), Width - Pad, 34, 24, 700, level.R, level.G, level.B, 1f);

        foreach (int percent in (int[])[100, 50, 0])
        {
            int y = (int)Y(percent);
            c.DrawPixelTextRight(string.Create(inv, $"{percent}%"), 44, y - 3, 1, TextSecondary);
            if (percent == 0)
            {
                c.FillRect(ChartX, y, ChartWidth, 1, Axis.R, Axis.G, Axis.B, 1f);
                continue;
            }

            for (int x = ChartX; x < ChartX + ChartWidth; x += 6)
            {
                c.FillRect(x, y, Math.Min(3, ChartX + ChartWidth - x), 1, Grid.R, Grid.G, Grid.B, 1f);
            }
        }

        DrawTimeLabels(c, now);

        foreach (var (from, to) in chart.Charging)
        {
            float x = X(from), width = X(to) - x;
            c.FillRect(x, ChartY, width, ChartHeight, Green.R, Green.G, Green.B, 0.14f);
            if (width >= 8)
            {
                DrawBolt(c, x + (width / 2), ChartY + ChartHeight - 12, 13, Green);
            }
        }

        // Solid while the device was on, dotted across the gaps
        (float X, float Y)? previousEnd = null;
        foreach (var run in chart.Runs)
        {
            var points = run.Select(p => (X: X(p.HoursAgo), Y: Y(p.Percent))).ToList();
            if (points[^1].X - points[0].X > 3)
            {
                c.FillBelowLine(points, ChartY, ChartY + ChartHeight, Line.R, Line.G, Line.B, 0.45f, 0.03f);
            }

            c.StrokeLine(points, 2.5f, Line.R, Line.G, Line.B, 1f);
            if (previousEnd is { } end)
            {
                DrawDotted(c, end, points[0]);
            }

            previousEnd = points[^1];
        }

        c.FillCircle(ChartX + ChartWidth, Y(device.BatteryPercent), 4.5f, 255, 255, 255, 1f);
        if (chart.Runs[0][0].HoursAgo < 1)
        {
            const string text = "HISTORY FILLS UP WHILE DOCKPULSE IS RUNNING";
            int x = ChartX + ((ChartWidth - PixelFont.Measure(text, 1)) / 2);
            c.DrawPixelText(text, x, ChartY + (ChartHeight / 2) + 13, 1, TextSecondary);
        }

        c.DrawPixelText(chart.DrainText, Pad, 207, 1, TextSecondary);
        c.DrawPixelTextRight(chart.TimeLeftText, Width - Pad, 207, 1, TextPrimary);
        return c.EncodePng();
    }

    private static float X(double hoursAgo) => (float)(ChartX + (ChartWidth * (1 - (hoursAgo / BatteryHistory.Hours))));

    private static float Y(int percent) => ChartY + (ChartHeight * (1 - (percent / 100f)));

    /// <summary>Clock times at 0, 6, 12 and 18 o'clock, and NOW at the right edge.</summary>
    private static void DrawTimeLabels(GdiCanvas c, DateTimeOffset now)
    {
        const int y = ChartY + ChartHeight + 9;
        const int lastLabel = ChartX + ChartWidth - 52;
        for (double ago = now.TimeOfDay.TotalHours % 6; ago <= BatteryHistory.Hours; ago += 6)
        {
            float x = X(ago);
            if (x <= lastLabel)
            {
                string text = now.AddHours(-ago).AddSeconds(30).ToString("HH:mm", CultureInfo.InvariantCulture);
                c.DrawPixelText(text, (int)Math.Max(ChartX, x - (PixelFont.Measure(text, 1) / 2f)), y, 1, TextSecondary);
            }
        }

        c.DrawPixelTextRight("NOW", ChartX + ChartWidth, y, 1, TextSecondary);
    }

    private static void DrawRing(GdiCanvas c, Ring ring, float cx, int cy, float cell)
    {
        var color = LevelColor(ring.Percent, ring.Charging);
        c.StrokeArc(cx, cy, RingRadius, 7, 1, Grid.R, Grid.G, Grid.B, 1f);
        c.StrokeArc(cx, cy, RingRadius, 7, Math.Max(1, ring.Percent) / 100f, color.R, color.G, color.B, 1f);

        if (ring.Glyph is not null)
        {
            c.DrawIcon(ring.Glyph, cx, cy, 24, TextPrimary.R, TextPrimary.G, TextPrimary.B, 1f);
        }
        else if (ring.Label == "Case")
        {
            c.StrokeRoundRect(cx - 13.9f, cy - 10.9f, 27.8f, 21.8f, 8.9f, 1.8f, TextPrimary.R, TextPrimary.G, TextPrimary.B, 1f);
            c.FillRect(cx - 13, cy - 2.9f, 26, 1.8f, TextPrimary.R, TextPrimary.G, TextPrimary.B, 1f);
        }
        else
        {
            DrawCentered(c, ring.Label[..1], cx, cy + 7, 20, 700, TextPrimary);
        }

        if (ring.Charging)
        {
            c.FillCircle(cx, cy - RingRadius, 9, Card.R, Card.G, Card.B, 1f);
            DrawBolt(c, cx, cy - RingRadius, 14, color);
        }

        string percent = string.Create(CultureInfo.InvariantCulture, $"{ring.Percent}%");
        DrawCentered(c, percent, cx, cy + 57, 17, 700, ring.Percent <= 20 && !ring.Charging ? color : TextPrimary);
        DrawCentered(c, Fit(c, ring.Label, 12, cell - 6), cx, cy + 76, 12, 400, TextSecondary);
    }

    private static List<Ring> GetRings(WirelessDeviceBattery device, IReadOnlyList<WirelessDeviceBattery> all)
    {
        if (device.Parts is { Count: > 1 } parts)
        {
            return [.. parts.Select(p => new Ring(p.Label, p.BatteryPercent, p.IsCharging, null))];
        }

        // "Mouse" says enough while there is only one
        string? kind = device.Kind switch
        {
            WirelessDeviceKind.Mouse => "Mouse",
            WirelessDeviceKind.Keyboard => "Keyboard",
            WirelessDeviceKind.Audio => "Headphones",
            WirelessDeviceKind.Controller => "Controller",
            _ => null,
        };
        string label = kind is not null && all.Count(d => d.Kind == device.Kind) == 1 ? kind : device.Name;
        return [new Ring(label, device.BatteryPercent, device.IsWiredOrCharging, WirelessBatteryService.GetDeviceGlyph(device.Kind))];
    }

    private static string LowestText(WirelessDeviceBattery lowest)
    {
        var inv = CultureInfo.InvariantCulture;
        string name = lowest.Name.Replace('\u2019', '\'');
        string text = string.Create(inv, $"LOWEST: {name} {lowest.BatteryPercent}%");

        // The bitmap font only knows Latin letters, and a very long name wouldn't fit
        return name.All(ch => PixelFont.Rows(ch) is not null) && PixelFont.Measure(text, 1) <= Width - (Pad * 2)
            ? text
            : string.Create(inv, $"LOWEST: {lowest.BatteryPercent}%");
    }

    internal static string Fit(GdiCanvas c, string text, int size, float width)
    {
        if (c.MeasureText(text, size, 400) <= width)
        {
            return text;
        }

        int length = text.Length - 1;
        while (length > 1 && c.MeasureText($"{text[..length].TrimEnd()}…", size, 400) > width)
        {
            length--;
        }

        return $"{text[..length].TrimEnd()}…";
    }

    private static void DrawDotted(GdiCanvas c, (float X, float Y) from, (float X, float Y) to)
    {
        float dx = to.X - from.X, dy = to.Y - from.Y, length = MathF.Sqrt((dx * dx) + (dy * dy));
        for (float at = 6; at < length - 3; at += 6)
        {
            c.FillCircle(from.X + (dx * at / length), from.Y + (dy * at / length), 1, TextSecondary.R, TextSecondary.G, TextSecondary.B, 0.7f);
        }
    }

    internal static void DrawBolt(GdiCanvas c, float x, float y, float size, (byte R, byte G, byte B) color) =>
        c.FillPolygon(
            [
                (x + (0.15f * size), y - (0.5f * size)),
                (x - (0.32f * size), y + (0.1f * size)),
                (x - (0.02f * size), y + (0.1f * size)),
                (x - (0.15f * size), y + (0.5f * size)),
                (x + (0.32f * size), y - (0.1f * size)),
                (x + (0.02f * size), y - (0.1f * size)),
            ],
            color.R,
            color.G,
            color.B,
            1f);

    private static void DrawCentered(GdiCanvas c, string text, float cx, int baseline, int size, int weight, (byte R, byte G, byte B) color) =>
        c.DrawTextCentered(text, cx, baseline, size, weight, color.R, color.G, color.B, 1f);

    internal static (byte R, byte G, byte B) LevelColor(int percent, bool charging) =>
        charging ? Green : percent <= 20 ? Red : percent <= 40 ? Amber : Green;

    internal static GdiCanvas StartCard(int height)
    {
        var c = new GdiCanvas(Width, height);
        c.FillCard(12, Card.R, Card.G, Card.B);
        c.StrokeRoundRect(0.5f, 0.5f, Width - 1, height - 1, 12, 1f, Border.R, Border.G, Border.B, 1f);
        return c;
    }
}
