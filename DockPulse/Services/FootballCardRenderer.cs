using System;
using System.Collections.Generic;
using System.Globalization;

namespace DockPulse.Services;

/// <summary>
/// The match card in the Football page's details pane, laid out like a scoreboard row: status pill,
/// home name and crest, kickoff time or score, away crest and name.
/// </summary>
public static class FootballCardRenderer
{
    private const int Width = 446;
    private const int Height = 96;
    private const int CrestRadius = 15;

    // Long club names use the first size at which they fit on two lines
    private static readonly int[] NameSizes = [14, 12, 11];

    public static byte[] RenderMatchPng(FootballMatch match, AiLogos.LogoBitmap? homeCrest, AiLogos.LogoBitmap? awayCrest)
    {
        var c = new GdiCanvas(Width, Height);
        c.FillCard(10, 0x3b, 0x3b, 0x3b);
        const int cy = Height / 2;
        const int midX = 236;
        int homeNameWidth = 104;

        // Status pill: live minute in mint, FT in grey, nothing before kickoff
        if (match.State != FootballMatchState.Scheduled)
        {
            bool live = match.State == FootballMatchState.Live;
            string label = live ? ShortStatus(match.StatusDetail) : "FT";
            int pw = Math.Max(26, c.MeasureText(label, 10, 700) + 14);
            homeNameWidth = Math.Min(homeNameWidth, midX - 76 - (14 + pw + 8)); // "90'+5'" needs a wider pill
            if (live)
            {
                c.FillRoundRect(14, cy - 10, pw, 20, 10, 0x5e, 0xf2, 0xc2, 1f);
                c.DrawTextCentered(label, 14 + (pw / 2f), cy + 4, 10, 700, 0x0b, 0x2a, 0x20, 1f);
            }
            else
            {
                c.FillRoundRect(14, cy - 10, pw, 20, 10, 0x5a, 0x5a, 0x5a, 1f);
                c.DrawTextCentered(label, 14 + (pw / 2f), cy + 4, 10, 700, 0xff, 0xff, 0xff, 1f);
            }
        }

        // Centre: kickoff time or score
        string centre = match.State == FootballMatchState.Scheduled
            ? match.Kickoff.ToString("HH:mm", CultureInfo.InvariantCulture)
            : $"{match.HomeScore} - {match.AwayScore}";
        bool scheduled = match.State == FootballMatchState.Scheduled;
        c.DrawTextCentered(centre, midX, cy + (scheduled ? 7 : 8), scheduled ? 19 : 22, 700, 0xff, 0xff, 0xff, 1f);

        // Crests either side of the centre (a plain disc until the crest has downloaded)
        DrawCrest(c, homeCrest, midX - 52, cy);
        DrawCrest(c, awayCrest, midX + 52, cy);

        // Names outside the crests, wrapping to two lines for long club names
        DrawName(c, match.Home.ShortName, midX - 76, cy, homeNameWidth, alignRight: true);
        DrawName(c, match.Away.ShortName, midX + 76, cy, 120, alignRight: false);

        return c.EncodePng();
    }

    /// <summary>"67'" or "HT" from ESPN's short detail (which can also be longer text).</summary>
    public static string ShortStatus(string detail)
    {
        if (string.IsNullOrWhiteSpace(detail))
        {
            return "LIVE";
        }

        string trimmed = detail.Trim();
        return trimmed.Length <= 7 ? trimmed : "LIVE";
    }

    private static void DrawCrest(GdiCanvas c, AiLogos.LogoBitmap? crest, float cx, float cy)
    {
        if (crest is { } bitmap)
        {
            c.DrawImage(bitmap.Rgba, bitmap.Width, bitmap.Height, cx - CrestRadius, cy - CrestRadius, CrestRadius * 2);
        }
        else
        {
            c.FillCircle(cx, cy, CrestRadius - 1, 0x5a, 0x5a, 0x5a, 1f);
        }
    }

    private static void DrawName(GdiCanvas c, string name, int edgeX, int cy, int maxWidth, bool alignRight)
    {
        int size = Array.Find(NameSizes, s => Wrap(c, name, maxWidth, s).TrueForAll(line => c.MeasureText(line, s, 700) <= maxWidth));
        size = size == 0 ? NameSizes[^1] : size;
        var lines = Wrap(c, name, maxWidth, size);
        for (int i = 0; i < lines.Count; i++)
        {
            int baseline = (int)Math.Round(cy + 5 + ((i - ((lines.Count - 1) / 2.0)) * 17));
            if (alignRight)
            {
                c.DrawTextRight(lines[i], edgeX, baseline, size, 700, 0xff, 0xff, 0xff, 1f);
            }
            else
            {
                c.DrawText(lines[i], edgeX, baseline, size, 700, 0xff, 0xff, 0xff, 1f);
            }
        }
    }

    private static List<string> Wrap(GdiCanvas c, string text, int maxWidth, int size)
    {
        var lines = new List<string> { string.Empty };
        foreach (var word in text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            string current = lines[^1];
            string attempt = current.Length == 0 ? word : current + " " + word;
            if (current.Length == 0 || c.MeasureText(attempt, size, 700) <= maxWidth)
            {
                lines[^1] = attempt;
            }
            else if (lines.Count < 2)
            {
                lines.Add(word);
            }
            else
            {
                lines[^1] = attempt; // third line would not fit: keep it on the second
            }
        }

        return lines;
    }
}
