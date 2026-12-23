using System;
using System.Collections.Generic;

namespace DockPulse.Services;

/// <summary>
/// Draws the Calendar card (blue gradient, month carousel, one week with a pill on today, the two other
/// calendars in the footer) as a PNG. Text uses Windows' Segoe UI through GDI so it looks like the rest
/// of Windows; shapes are drawn with anti-aliased signed distances. Rendered at 2x for sharp text.
/// </summary>
public static class CalendarRenderer
{
    private static readonly (byte R, byte G, byte B) Top = (0x40, 0x50, 0x8a);
    private static readonly (byte R, byte G, byte B) Bottom = (0x28, 0x33, 0x6a);

    // Command Palette scales the card to the page width, so it spans the panel like the buttons below.
    // The window gets a wide card; the Dock panel's page column is 474 px and gets a narrow one.
    private static readonly WeekLayout Wide = new(
        Width: 800, Height: 244, Left: 24, YearSize: 18, YearY: 34, MonthY: 100, MonthSize: 38, NextMonthSize: 32,
        MonthGap: 40, DotOffset: 44, PillWidth: 52, PillHeight: 86, PillY: 118, LetterY: 146, DaySize: 23, DayY: 188);

    private static readonly WeekLayout Narrow = new(
        Width: 474, Height: 240, Left: 20, YearSize: 16, YearY: 30, MonthY: 84, MonthSize: 30, NextMonthSize: 26,
        MonthGap: 28, DotOffset: 35, PillWidth: 46, PillHeight: 76, PillY: 100, LetterY: 124, DaySize: 21, DayY: 160);

    private sealed record WeekLayout(
        int Width,
        int Height,
        int Left,
        int YearSize,
        int YearY,
        int MonthY,
        int MonthSize,
        int NextMonthSize,
        int MonthGap,
        int DotOffset,
        int PillWidth,
        int PillHeight,
        int PillY,
        int LetterY,
        int DaySize,
        int DayY);

    public sealed record WeekDay(DateTime Date, int Day, bool InCurrentMonth, bool IsToday, string Letter);

    public sealed record CardData(
        int Year,
        string Month,
        IReadOnlyList<string> NextMonths,
        IReadOnlyList<WeekDay> Week,
        string FooterLeftLabel,
        string FooterLeft,
        string FooterRightLabel,
        string FooterRight);

    /// <param name="Day">Day number, or null for a day of the month before or after.</param>
    /// <param name="IsToday">True for today's date.</param>
    public sealed record MonthDay(int? Day, bool IsToday);

    public sealed record MonthWeek(bool IsShownWeek, IReadOnlyList<MonthDay> Days);

    public sealed record MonthData(IReadOnlyList<string> Letters, IReadOnlyList<MonthWeek> Weeks);

    /// <param name="data">What to draw.</param>
    /// <param name="narrow">True for the Dock panel, false for the Command Palette window.</param>
    public static byte[] RenderPng(CardData data, bool narrow)
    {
        var l = narrow ? Narrow : Wide;
        var c = new GdiCanvas(l.Width, l.Height);
        var inv = System.Globalization.CultureInfo.InvariantCulture;

        // Background: vertical gradient inside a rounded card
        c.FillRoundRectGradient(0, 0, l.Width, l.Height, 16, Top, Bottom);

        // Year, top left
        c.DrawText(data.Year.ToString(inv), l.Left, l.YearY, l.YearSize, 600, 255, 255, 255, 1f);

        // Month carousel: current month, then the next ones faded and cut off at the right edge
        int curW = c.MeasureText(data.Month, l.MonthSize, 700);
        c.DrawText(data.Month, l.Left, l.MonthY, l.MonthSize, 700, 255, 255, 255, 1f);
        c.FillCircle(l.Left + (curW / 2f), l.MonthY - l.DotOffset, 2.5f, 255, 255, 255, 1f);
        float x = l.Left + curW + l.MonthGap;
        foreach (var next in data.NextMonths)
        {
            if (x >= l.Width)
            {
                break;
            }

            c.DrawText(next, (int)x, l.MonthY, l.NextMonthSize, 700, 255, 255, 255, 0.22f);
            x += c.MeasureText(next, l.NextMonthSize, 700) + l.MonthGap;
        }

        // Week strip across the full width, with a pill on today
        float colW = (l.Width - (l.Left * 2)) / 7f;
        for (int i = 0; i < data.Week.Count && i < 7; i++)
        {
            var d = data.Week[i];
            float cx = l.Left + (colW * i) + (colW / 2);
            if (d.IsToday)
            {
                c.FillRoundRect(cx - (l.PillWidth / 2f), l.PillY, l.PillWidth, l.PillHeight, l.PillWidth / 2f, 0x6c, 0x7b, 0xff, 1f);
            }

            c.DrawTextCentered(d.Letter, cx, l.LetterY, 13, 600, 255, 255, 255, d.IsToday ? 0.85f : 0.5f);
            c.DrawTextCentered(d.Day.ToString(inv), cx, l.DayY, l.DaySize, d.IsToday ? 700 : 500, 255, 255, 255, d.InCurrentMonth || d.IsToday ? 1f : 0.45f);
        }

        if (narrow)
        {
            DrawNarrowFooter(c, data, l);
        }
        else
        {
            DrawWideFooter(c, data, l);
        }

        return c.EncodePng();
    }

    /// <summary>Today in the two other calendars, on one line.</summary>
    private static void DrawWideFooter(GdiCanvas c, CardData data, WeekLayout l)
    {
        c.FillRect(l.Left, 214, l.Width - (l.Left * 2), 1, 255, 255, 255, 0.12f);
        int leftLabelW = c.MeasureText(data.FooterLeftLabel, 11, 600);
        int rightLabelW = c.MeasureText(data.FooterRightLabel, 11, 600);
        c.DrawText(data.FooterLeftLabel, l.Left, 235, 11, 600, 255, 255, 255, 0.45f);
        c.DrawText(data.FooterRightLabel, l.Width - l.Left - rightLabelW, 235, 11, 600, 255, 255, 255, 0.45f);
        c.DrawText(data.FooterLeft, l.Left + leftLabelW + 10, 235, 14, 600, 255, 255, 255, 1f);
        int rightW = c.MeasureText(data.FooterRight, 14, 600);
        c.DrawText(data.FooterRight, l.Width - l.Left - rightLabelW - 10 - rightW, 235, 14, 600, 255, 255, 255, 1f);
    }

    /// <summary>The same with each label above its date, so two long dates still fit side by side.</summary>
    private static void DrawNarrowFooter(GdiCanvas c, CardData data, WeekLayout l)
    {
        int right = l.Width - l.Left;
        c.FillRect(l.Left, 188, right - l.Left, 1, 255, 255, 255, 0.12f);
        c.DrawText(data.FooterLeftLabel, l.Left, 206, 10, 600, 255, 255, 255, 0.5f);
        c.DrawText(data.FooterLeft, l.Left, 225, 14, 600, 255, 255, 255, 1f);
        c.DrawTextRight(data.FooterRightLabel, right, 206, 10, 600, 255, 255, 255, 0.5f);
        c.DrawTextRight(data.FooterRight, right, 225, 14, 600, 255, 255, 255, 1f);
    }

    /// <summary>
    /// The whole month beside the week card in the Dock panel: the week on that card is marked and today has
    /// the same pill.
    /// </summary>
    public static byte[] RenderMonthPng(MonthData data)
    {
        const int width = 446, height = 330, padX = 14, gridTop = 50;
        var c = new GdiCanvas(width, height);
        c.FillRoundRectGradient(0, 0, width, height, 16, Top, Bottom);

        float colW = (width - (padX * 2)) / 7f;
        for (int i = 0; i < data.Letters.Count && i < 7; i++)
        {
            c.DrawTextCentered(data.Letters[i], padX + (colW * (i + 0.5f)), 34, 12, 600, 255, 255, 255, 0.5f);
        }

        float rowH = (height - gridTop - 14) / (float)data.Weeks.Count;
        for (int r = 0; r < data.Weeks.Count; r++)
        {
            var week = data.Weeks[r];
            float cy = gridTop + (rowH * (r + 0.5f));
            if (week.IsShownWeek)
            {
                c.FillRoundRect(padX, cy - 19, width - (padX * 2), 38, 19, 255, 255, 255, 0.09f);
            }

            for (int i = 0; i < week.Days.Count && i < 7; i++)
            {
                if (week.Days[i] is not { Day: int day } d)
                {
                    continue;
                }

                float cx = padX + (colW * (i + 0.5f));
                if (d.IsToday)
                {
                    c.FillRoundRect(cx - 21, cy - 19, 42, 38, 19, 0x6c, 0x7b, 0xff, 1f);
                }

                string text = day.ToString(System.Globalization.CultureInfo.InvariantCulture);
                c.DrawTextCentered(text, cx, (int)Math.Round(cy + 6), 17, d.IsToday ? 700 : 500, 255, 255, 255, 1f);
            }
        }

        return c.EncodePng();
    }
}
