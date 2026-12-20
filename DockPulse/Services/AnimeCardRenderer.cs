using System;
using System.Collections.Generic;
using System.Globalization;
using DockPulse.Pages;

namespace DockPulse.Services;

/// <summary>
/// Renders the Anime episode card in the Anime page's details pane (dark theme matching DockPulse charts):
/// cover poster on the left, EP badge, title, local countdown/air time, and episode progress bar on the right.
/// </summary>
internal static class AnimeCardRenderer
{
    public const int Width = 320;
    public const int Height = 114;

    public static byte[] RenderEpisodePng(AnimeEntry anime, AiLogos.LogoBitmap? cover, DateTime now)
    {
        var c = new GdiCanvas(Width, Height, scale: 1);

        // Card background (#1C2028) & border (#343B4A) matching NetworkChartRenderer dark palette
        c.FillCard(12, 28, 32, 40);
        c.StrokeRoundRect(0.5f, 0.5f, Width - 1, Height - 1, 12, 1f, 52, 59, 74, 1f);

        // Left poster tile (60x86): real cover art if cached, otherwise accent tile with monogram
        const float px = 14, py = 14, pw = 60, ph = 86;
        if (cover is { } bmp)
        {
            c.DrawImageRoundedCover(bmp.Rgba, bmp.Width, bmp.Height, px, py, pw, ph, 7);
            c.StrokeRoundRect(px, py, pw, ph, 7, 1f, 255, 255, 255, 0.22f);
        }
        else
        {
            var (ar, ag, ab) = ParseHexColor(anime.AccentColor);
            c.FillRoundRect(px, py, pw, ph, 7, ar, ag, ab, 0.92f);
            c.StrokeRoundRect(px, py, pw, ph, 7, 1f, 255, 255, 255, 0.22f);
            c.DrawTextCentered(GetMonogram(anime.Title), px + (pw / 2f), (int)(py + (ph / 2f) + 2), 18, 700, 255, 255, 255, 1f);
            c.DrawTextCentered(anime.Format.ToUpperInvariant(), px + (pw / 2f), (int)(py + ph - 9), 9, 600, 255, 255, 255, 0.78f);
        }

        const int rx = 88;
        const int rw = Width - rx - 14;

        // Top-left micro-label + top-right EP pill
        string topLabel = anime.NextEpisode.HasValue ? "NEXT EPISODE" : "STATUS";
        c.DrawText(topLabel, rx, 24, 9, 600, 156, 168, 188, 1f);

        string badge = anime.NextEpisode is { } ep
            ? string.Create(CultureInfo.InvariantCulture, $"EP {ep}")
            : "TBA";
        int badgeW = Math.Max(38, c.MeasureText(badge, 10, 700) + 14);
        int badgeX = Width - 14 - badgeW;
        c.FillRoundRect(badgeX, 12, badgeW, 19, 9.5f, 56, 189, 248, 0.16f);
        c.StrokeRoundRect(badgeX, 12, badgeW, 19, 9.5f, 1f, 56, 189, 248, 0.48f);
        c.DrawTextCentered(badge, badgeX + (badgeW / 2f), 25, 10, 700, 125, 211, 252, 1f);

        // Anime title (wrapped up to 2 lines)
        var lines = Wrap(c, anime.Title, rw, sizePx: 14, weight: 700);
        for (int i = 0; i < lines.Count; i++)
        {
            c.DrawText(lines[i], rx, 45 + (i * 17), 14, 700, 241, 245, 249, 1f);
        }

        // Countdown + local air time
        int infoBaseline = lines.Count > 1 ? 81 : 69;
        if (anime.NextAirLocal is { } air)
        {
            string cd = FootballPage.FormatCountdown(air, now);
            string cdText = string.IsNullOrEmpty(cd) ? "STARTING SOON" : $"IN {cd.ToUpperInvariant()}";
            string whenText = $"  •  {FootballPage.FormatWhen(air).ToUpperInvariant()}";

            c.DrawText(cdText, rx, infoBaseline, 10, 700, 125, 211, 252, 1f);
            int cdW = c.MeasureText(cdText, 10, 700);
            c.DrawText(whenText, rx + cdW, infoBaseline, 10, 600, 156, 168, 188, 1f);
        }
        else
        {
            string statusText = string.Equals(anime.Status, "FINISHED", StringComparison.OrdinalIgnoreCase)
                ? "FINISHED AIRING"
                : "RELEASE DATE TBA";
            c.DrawText(statusText, rx, infoBaseline, 10, 600, 156, 168, 188, 1f);
        }

        // Bottom episode progress bar + label
        const int barY = Height - 20;
        const int barH = 6;
        c.FillRoundRect(rx, barY, rw, barH, 3, 36, 41, 52, 1f);

        string progLabel;
        if (anime.NextEpisode is { } nextNum && anime.TotalEpisodes is { } total && total > 0)
        {
            int aired = Math.Max(0, nextNum - 1);
            float frac = Math.Clamp(aired / (float)total, 0.08f, 1f);
            c.FillRoundRect(rx, barY, Math.Max(6, (int)Math.Round(rw * frac)), barH, 3, 167, 139, 250, 1f);
            progLabel = string.Create(CultureInfo.InvariantCulture, $"{aired}/{total} AIRED");
        }
        else if (anime.NextEpisode.HasValue)
        {
            c.FillRoundRect(rx, barY, (int)Math.Round(rw * 0.62f), barH, 3, 56, 189, 248, 1f);
            progLabel = "ONGOING";
        }
        else if (string.Equals(anime.Status, "FINISHED", StringComparison.OrdinalIgnoreCase))
        {
            c.FillRoundRect(rx, barY, rw, barH, 3, 167, 139, 250, 1f);
            progLabel = anime.TotalEpisodes is { } tot
                ? string.Create(CultureInfo.InvariantCulture, $"{tot}/{tot} AIRED")
                : "FINISHED";
        }
        else
        {
            progLabel = "UPCOMING";
        }

        c.DrawTextRight(progLabel, Width - 14, barY - 4, 9, 600, 156, 168, 188, 1f);
        return c.EncodePng();
    }

    private static List<string> Wrap(GdiCanvas c, string text, int maxWidth, int sizePx, int weight)
    {
        var lines = new List<string> { string.Empty };
        foreach (var word in text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            string current = lines[^1];
            string attempt = current.Length == 0 ? word : current + " " + word;
            if (current.Length == 0 || c.MeasureText(attempt, sizePx, weight) <= maxWidth)
            {
                lines[^1] = attempt;
            }
            else if (lines.Count < 2)
            {
                lines.Add(word);
            }
            else
            {
                lines[^1] = TruncateToFit(c, attempt, maxWidth, sizePx, weight);
                break;
            }
        }

        return lines;
    }

    private static string TruncateToFit(GdiCanvas c, string text, int maxWidth, int sizePx, int weight)
    {
        string trimmed = text;
        while (trimmed.Length > 3 && c.MeasureText(trimmed + "…", sizePx, weight) > maxWidth)
        {
            trimmed = trimmed[..^1].TrimEnd();
        }

        return trimmed + "…";
    }

    private static string GetMonogram(string title)
    {
        var words = title.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length >= 2)
        {
            return $"{char.ToUpperInvariant(words[0][0])}{char.ToUpperInvariant(words[1][0])}";
        }

        return title.Length >= 2
            ? title[..2].ToUpperInvariant()
            : title.ToUpperInvariant();
    }

    private static (byte R, byte G, byte B) ParseHexColor(string hex)
    {
        string s = (hex ?? string.Empty).Trim().TrimStart('#');
        if (s.Length == 6 &&
            byte.TryParse(s[0..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte r) &&
            byte.TryParse(s[2..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte g) &&
            byte.TryParse(s[4..6], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte b))
        {
            return (r, g, b);
        }

        return (56, 189, 248);
    }
}
