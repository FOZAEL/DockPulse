using System;
using System.Globalization;

namespace DockPulse.Services;

/// <summary>
/// The Today page's progress card: a bar for the checklist, one segment per glass of water, and the coffee
/// status. Same dark palette and bitmap labels as the Network and AI Usage cards.
/// </summary>
internal static class TodayCardRenderer
{
    private const int Width = 446;
    private const int Height = 176;
    private const int Pad = 18;
    private const int BarWidth = Width - (Pad * 2);
    private const int BarHeight = 11;

    // More glasses than this would make the segments too thin, so the water row becomes one bar
    private const int MaxWaterSegments = 16;

    private static readonly (byte R, byte G, byte B) TextPrimary = (241, 245, 249);
    private static readonly (byte R, byte G, byte B) TextSecondary = (156, 168, 188);
    private static readonly (byte R, byte G, byte B) Track = (36, 41, 52);
    private static readonly (byte R, byte G, byte B) Cyan = (56, 189, 248);
    private static readonly (byte R, byte G, byte B) Violet = (167, 139, 250);
    private static readonly (byte R, byte G, byte B) Green = (52, 211, 153);
    private static readonly (byte R, byte G, byte B) Amber = (251, 191, 36);

    public static byte[] RenderPng(TodaySnapshot today)
    {
        var inv = CultureInfo.InvariantCulture;
        var c = new GdiCanvas(Width, Height);
        c.FillCard(12, 28, 32, 40);
        c.StrokeRoundRect(0.5f, 0.5f, Width - 1, Height - 1, 12, 1f, 52, 59, 74, 1f);

        c.DrawPixelText("DAILY CHECKLIST", Pad, 14, 2, TextPrimary);
        c.DrawPixelText(today.Date.ToString("ddd, MMM d", inv).ToUpperInvariant(), Pad, 34, 1, TextSecondary);

        bool allDone = today.DoneCount >= today.TotalCount;
        DrawRow(c, 60, "DONE", string.Create(inv, $"{today.DoneCount} OF {today.TotalCount}"), allDone ? Green : TextPrimary);
        DrawBar(c, 75, today.DoneCount, today.TotalCount, allDone ? Green : Cyan);

        int goal = Math.Max(1, today.WaterGoal);
        bool goalMet = today.Water >= goal;
        string water = goalMet
            ? string.Create(inv, $"{today.Water} OF {goal}  GOAL MET")
            : string.Create(inv, $"{today.Water} OF {goal} GLASSES");
        DrawRow(c, 104, "WATER", water, goalMet ? Green : TextPrimary);
        DrawWater(c, 119, today.Water, goal, goalMet ? Green : Violet);

        string coffeeTime = TodayService.FormatMinutes(today.CoffeeTimeMinutes);
        var (coffee, coffeeColor) = today.CoffeeDone ? ("DONE", Green)
            : today.IsCoffeeDue ? ($"DUE SINCE {coffeeTime}", Amber)
            : ($"AT {coffeeTime}", TextPrimary);
        DrawRow(c, 148, "COFFEE", coffee, coffeeColor);

        return c.EncodePng();
    }

    private static void DrawRow(GdiCanvas c, int y, string label, string value, (byte R, byte G, byte B) valueColor)
    {
        c.DrawPixelText(label, Pad, y, 1, TextPrimary);
        c.DrawPixelTextRight(value, Width - Pad, y, 1, valueColor);
    }

    private static void DrawWater(GdiCanvas c, int y, int glasses, int goal, (byte R, byte G, byte B) color)
    {
        if (goal > MaxWaterSegments)
        {
            DrawBar(c, y, glasses, goal, color);
            return;
        }

        const float gap = 5;
        float segment = (BarWidth - (gap * (goal - 1))) / goal;
        for (int i = 0; i < goal; i++)
        {
            Fill(c, Pad + (i * (segment + gap)), y, segment, 4, i < glasses ? color : Track);
        }
    }

    private static void DrawBar(GdiCanvas c, int y, int value, int total, (byte R, byte G, byte B) color)
    {
        const float radius = BarHeight / 2f;
        Fill(c, Pad, y, BarWidth, radius, Track);
        if (value > 0)
        {
            float width = BarWidth * Math.Min(1f, value / (float)Math.Max(1, total));
            Fill(c, Pad, y, Math.Max(BarHeight, width), radius, color);
        }
    }

    private static void Fill(GdiCanvas c, float x, int y, float width, float radius, (byte R, byte G, byte B) color) =>
        c.FillRoundRect(x, y, width, BarHeight, radius, color.R, color.G, color.B, 1f);
}
