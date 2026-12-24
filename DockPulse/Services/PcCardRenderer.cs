using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using DockPulse.Helpers;
using static DockPulse.Services.BatteryCardRenderer;

namespace DockPulse.Services;

/// <summary>A line on a card: what it is on the left, its value on the right.</summary>
internal readonly record struct CardFact(string Label, string Value, TagTone Tone = TagTone.Default);

/// <summary>What the big ring shows.</summary>
internal readonly record struct CardRing(int Percent, string Text, string Caption, TagTone Tone);

/// <summary>The cards of the PC Battery and PC Disks pages, in the style of the wireless battery cards.</summary>
internal static class PcCardRenderer
{
    private const int ChartX = 52;
    private const int ChartY = 62;
    private const int ChartWidth = 376;
    private const int ChartHeight = 104;
    private const int DriveRowHeight = 52;

    /// <summary>A big ring on the left, up to five facts on the right.</summary>
    public static byte[] RenderRingPng(string title, string subtitle, CardRing ring, IReadOnlyList<CardFact> facts)
    {
        var c = StartCard(Height);
        DrawHeader(c, title, subtitle);

        const int cx = 94, cy = 136, radius = 60, thickness = 12;
        var color = ring.Tone == TagTone.Default ? Axis : ToneColor(ring.Tone);
        c.StrokeArc(cx, cy, radius, thickness, 1, Grid.R, Grid.G, Grid.B, 1f);
        c.StrokeArc(cx, cy, radius, thickness, Math.Max(1, ring.Percent) / 100f, color.R, color.G, color.B, 1f);
        c.DrawTextCentered(ring.Text, cx, cy + 3, 30, 700, TextPrimary.R, TextPrimary.G, TextPrimary.B, 1f);
        c.DrawPixelText(ring.Caption, cx - (PixelFont.Measure(ring.Caption, 1) / 2), cy + 17, 1, TextSecondary);

        const int left = 190, right = Width - Pad;
        float step = Math.Min(38, 152f / facts.Count), top = cy - (step * facts.Count / 2);
        for (int i = 0; i < facts.Count; i++)
        {
            float middle = top + (step * (i + 0.5f));
            if (i > 0)
            {
                c.FillRect(left, MathF.Round(middle - (step / 2)), right - left, 1, Grid.R, Grid.G, Grid.B, 1f);
            }

            int baseline = (int)MathF.Round(middle + 4.5f);
            var value = facts[i].Tone == TagTone.Default ? TextPrimary : ToneColor(facts[i].Tone);
            c.DrawText(facts[i].Label, left, baseline, 13, 400, TextSecondary.R, TextSecondary.G, TextSecondary.B, 1f);
            c.DrawTextRight(facts[i].Value, right, baseline, 14, 600, value.R, value.G, value.B, 1f);
        }

        return c.EncodePng();
    }

    /// <summary>How much a full charge held over time, as a share of a new battery.</summary>
    /// <param name="points">Oldest first; the last one is now.</param>
    /// <param name="percent">The health now.</param>
    /// <param name="tone">Color of the health.</param>
    /// <param name="hasHistory">False while there are only a few days to show.</param>
    /// <param name="note">The line under the chart.</param>
    public static byte[] RenderCapacityPng(IReadOnlyList<CapacityPoint> points, int percent, TagTone tone, bool hasHistory, string note)
    {
        var c = StartCard(Height);
        DrawHeader(c, "CAPACITY HISTORY", "FULL CHARGE COMPARED WITH NEW");
        var color = ToneColor(tone);
        c.DrawTextRight(string.Create(CultureInfo.InvariantCulture, $"{percent}%"), Width - Pad, 34, 24, 700, color.R, color.G, color.B, 1f);

        int low = (int)Math.Clamp(Math.Floor((points.Min(p => p.Percent) - 5) / 20) * 20, 0, 80);
        float Y(double value) => (float)(ChartY + (ChartHeight * (100 - value) / (100 - low)));
        foreach (int value in (int[])[100, (100 + low) / 2, low])
        {
            int y = (int)Y(value);
            c.DrawPixelTextRight(string.Create(CultureInfo.InvariantCulture, $"{value}%"), 44, y - 3, 1, TextSecondary);
            if (value == low)
            {
                c.FillRect(ChartX, y, ChartWidth, 1, Axis.R, Axis.G, Axis.B, 1f);
                continue;
            }

            for (int x = ChartX; x < ChartX + ChartWidth; x += 6)
            {
                c.FillRect(x, y, Math.Min(3, ChartX + ChartWidth - x), 1, Grid.R, Grid.G, Grid.B, 1f);
            }
        }

        if (hasHistory)
        {
            DateTime from = points[0].At.LocalDateTime, to = points[^1].At.LocalDateTime;
            float X(DateTime at) => (float)(ChartX + (ChartWidth * ((at - from) / (to - from))));
            var line = points.Select(p => (X: X(p.At.LocalDateTime), Y: Y(p.Percent))).ToList();
            c.FillBelowLine(line, ChartY, ChartY + ChartHeight, Line.R, Line.G, Line.B, 0.45f, 0.03f);
            c.StrokeLine(line, 2.5f, Line.R, Line.G, Line.B, 1f);
            DrawDates(c, from, to, X);
        }

        c.DrawPixelTextRight("NOW", ChartX + ChartWidth, ChartY + ChartHeight + 9, 1, TextSecondary);
        c.FillCircle(ChartX + ChartWidth, Y(points[^1].Percent), 4.5f, 255, 255, 255, 1f);
        c.DrawPixelText(note, Pad, 207, 1, TextSecondary);
        return c.EncodePng();
    }

    /// <summary>A drawn battery with three facts underneath.</summary>
    public static byte[] RenderChargePng(int percent, bool charging, string state, IReadOnlyList<CardFact> facts)
    {
        var c = StartCard(Height);
        DrawHeader(c, "CHARGE NOW", state);

        const int x = Pad, y = 62, width = 398, height = 76;
        var color = LevelColor(percent, charging);
        c.StrokeRoundRect(x, y, width, height, 15.5f, 3, Axis.R, Axis.G, Axis.B, 1f);
        c.FillRoundRect(x + width + 3, y + (height / 2) - 13, 7, 26, 3, Axis.R, Axis.G, Axis.B, 1f);
        c.FillRoundRect(x + 7, y + 7, Math.Max(16, (width - 14) * percent / 100f), height - 14, 9, color.R, color.G, color.B, 0.55f);
        string text = string.Create(CultureInfo.InvariantCulture, $"{percent}%");
        c.DrawTextCentered(text, x + (width / 2), y + (height / 2) + 12, 32, 700, TextPrimary.R, TextPrimary.G, TextPrimary.B, 1f);
        if (charging)
        {
            DrawBolt(c, x + (width / 2) + 52, y + (height / 2), 26, TextPrimary);
        }

        for (int i = 0; i < facts.Count; i++)
        {
            int left = Pad + (i * 140);
            c.DrawText(facts[i].Label, left, 172, 12, 400, TextSecondary.R, TextSecondary.G, TextSecondary.B, 1f);
            c.DrawText(facts[i].Value, left, 195, 17, 600, TextPrimary.R, TextPrimary.G, TextPrimary.B, 1f);
        }

        return c.EncodePng();
    }

    /// <summary>One bar per drive.</summary>
    public static byte[] RenderDrivesPng(IReadOnlyList<PcDrive> drives, string subtitle)
    {
        var c = StartCard(Math.Max(Height, 72 + (drives.Count * DriveRowHeight)));
        DrawHeader(c, "ALL DRIVES", subtitle);
        for (int i = 0; i < drives.Count; i++)
        {
            var drive = drives[i];
            int y = 66 + (i * DriveRowHeight);
            string free = $"{PcDiskService.FormatSize(drive.Free)} free";
            int labelWidth = Width - Pad - c.MeasureText(free, 14, 600) - 12 - 42;
            c.DrawText(drive.Letter, Pad, y + 12, 14, 700, TextPrimary.R, TextPrimary.G, TextPrimary.B, 1f);
            c.DrawText(Fit(c, drive.Label, 13, labelWidth), 42, y + 12, 13, 400, TextSecondary.R, TextSecondary.G, TextSecondary.B, 1f);
            c.DrawTextRight(free, Width - Pad, y + 12, 14, 600, TextPrimary.R, TextPrimary.G, TextPrimary.B, 1f);

            const int barWidth = Width - (Pad * 2);
            var tone = DriveTone(drive.UsedPercent);
            var color = ToneColor(tone == TagTone.Default ? TagTone.Accent : tone);
            c.FillRoundRect(Pad, y + 22, barWidth, 11, 5.5f, Track.R, Track.G, Track.B, 1f);
            c.FillRoundRect(Pad, y + 22, Math.Max(11, barWidth * drive.UsedPercent / 100f), 11, 5.5f, color.R, color.G, color.B, 1f);
        }

        return c.EncodePng();
    }

    /// <summary>Yellow from 75% full, red from 90%.</summary>
    public static TagTone DriveTone(int usedPercent) =>
        usedPercent >= 90 ? TagTone.Danger : usedPercent >= 75 ? TagTone.Warn : TagTone.Default;

    /// <summary>A label where each month starts, or each year when there is more than one.</summary>
    private static void DrawDates(GdiCanvas c, DateTime from, DateTime to, Func<DateTime, float> x)
    {
        bool years = (to - from).TotalDays > 366;
        var at = years ? new DateTime(from.Year + 1, 1, 1) : new DateTime(from.Year, from.Month, 1).AddMonths(1);
        float last = -100;
        for (; at < to; at = years ? at.AddYears(1) : at.AddMonths(1))
        {
            float center = x(at);
            if (center < ChartX + 8 || center > ChartX + ChartWidth - 40 || center - last < 40)
            {
                continue;
            }

            string text = at.ToString(years ? "yyyy" : "MMM", CultureInfo.InvariantCulture);
            c.DrawPixelText(text, (int)MathF.Round(center - (PixelFont.Measure(text, 1) / 2f)), ChartY + ChartHeight + 9, 1, TextSecondary);
            last = center;
        }
    }

    private static void DrawHeader(GdiCanvas c, string title, string subtitle)
    {
        c.DrawPixelText(title, Pad, 14, 2, TextPrimary);

        // The bitmap font only knows Latin letters; a drive can have any name
        if (subtitle.All(ch => PixelFont.Rows(ch) is not null))
        {
            c.DrawPixelText(subtitle, Pad, 34, 1, TextSecondary);
        }
        else
        {
            c.DrawText(Fit(c, subtitle, 11, Width - (Pad * 2)), Pad, 43, 11, 400, TextSecondary.R, TextSecondary.G, TextSecondary.B, 1f);
        }
    }

    private static (byte R, byte G, byte B) ToneColor(TagTone tone) => tone switch
    {
        TagTone.Ok => Green,
        TagTone.Warn => Amber,
        TagTone.Danger => Red,
        TagTone.Accent => Line,
        _ => TextPrimary,
    };
}
