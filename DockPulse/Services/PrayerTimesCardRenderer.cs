using System;
using System.Globalization;

namespace DockPulse.Services;

/// <summary>
/// Today's prayer times as a list, shown beside the dial in the Dock panel. Same colors as the dial:
/// passed times in grey, the next one in cyan, later ones in violet.
/// </summary>
internal static class PrayerTimesCardRenderer
{
    private const int Width = 446;
    private const int Pad = 18;
    private const int RowsTop = 58;
    private const int RowHeight = 40;

    private static readonly (byte R, byte G, byte B) TextPrimary = (241, 245, 249);
    private static readonly (byte R, byte G, byte B) TextSecondary = (156, 168, 188);
    private static readonly (byte R, byte G, byte B) Cyan = (56, 189, 248);
    private static readonly (byte R, byte G, byte B) CyanText = (125, 211, 252);
    private static readonly (byte R, byte G, byte B) Violet = (167, 139, 250);
    private static readonly (byte R, byte G, byte B) PassedDot = (100, 116, 139);
    private static readonly (byte R, byte G, byte B) PassedText = (118, 131, 150);

    public static byte[] RenderPng(PrayerScheduleSnapshot snapshot)
    {
        var inv = CultureInfo.InvariantCulture;
        var entries = snapshot.TodayEntries;
        int height = RowsTop + (entries.Count * RowHeight) + 12;

        var c = new GdiCanvas(Width, height);
        c.FillCard(12, 28, 32, 40);
        c.StrokeRoundRect(0.5f, 0.5f, Width - 1, height - 1, 12, 1f, 52, 59, 74, 1f);
        c.DrawPixelText("TODAY'S TIMES", Pad, 14, 2, TextPrimary);
        c.DrawPixelText(snapshot.RegionNow.ToString("ddd, MMM d", inv).ToUpperInvariant(), Pad, 34, 1, TextSecondary);

        for (int i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            int y = RowsTop + (i * RowHeight);
            int middle = y + (RowHeight / 2);
            bool isTarget = IsTarget(entry, snapshot);
            bool isPassed = !isTarget && entry.Time <= snapshot.RegionNow; // like the dial

            if (isTarget)
            {
                c.FillRoundRect(10, y + 2, Width - 20, RowHeight - 4, 9, Cyan.R, Cyan.G, Cyan.B, 0.14f);
                c.StrokeRoundRect(10, y + 2, Width - 20, RowHeight - 4, 9, 1f, Cyan.R, Cyan.G, Cyan.B, 0.55f);
            }
            else if (i > 0 && !IsTarget(entries[i - 1], snapshot))
            {
                c.FillRect(Pad, y, Width - (Pad * 2), 1, 44, 50, 64, 1f);
            }

            var dot = isTarget ? Cyan : isPassed ? PassedDot : Violet;
            c.FillCircle(Pad + 6, middle, 4, dot.R, dot.G, dot.B, 1f);

            // After Isha the next prayer is tomorrow's Fajr, which can differ from today's by a minute
            var time = isTarget && snapshot.NextPrayerIsTomorrow && !snapshot.IsExactPrayerMinute ? snapshot.NextPrayerTime : entry.Time;
            var text = isTarget ? CyanText : isPassed ? PassedText : TextPrimary;
            c.DrawText(entry.Name, Pad + 22, middle + 5, 15, isTarget ? 700 : 600, text.R, text.G, text.B, 1f);
            c.DrawTextRight(time.ToString("HH:mm", inv), Width - Pad, middle + 6, 17, 700, text.R, text.G, text.B, 1f);

            string status = isTarget ? TargetStatus(snapshot) : isPassed ? "PASSED" : string.Empty;
            c.DrawPixelTextRight(status, Width - Pad - 62, middle - 3, 1, text);
        }

        return c.EncodePng();
    }

    private static bool IsTarget(PrayerEntry entry, PrayerScheduleSnapshot snapshot) =>
        string.Equals(entry.Name, snapshot.CardPrayerName, StringComparison.OrdinalIgnoreCase);

    private static string TargetStatus(PrayerScheduleSnapshot snapshot)
    {
        if (snapshot.IsExactPrayerMinute)
        {
            return "NOW";
        }

        int minutes = Math.Max(0, (int)Math.Ceiling(snapshot.TimeUntilNext.TotalMinutes));
        string left = minutes >= 60
            ? string.Create(CultureInfo.InvariantCulture, $"IN {minutes / 60}H {minutes % 60}M")
            : string.Create(CultureInfo.InvariantCulture, $"IN {minutes}M");
        return snapshot.NextPrayerIsTomorrow ? $"TOMORROW  •  {left}" : left;
    }
}
