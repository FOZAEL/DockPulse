using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DockPulse.Commands;
using DockPulse.Helpers;
using DockPulse.Services;
using Microsoft.CommandPalette.Extensions;
using Microsoft.CommandPalette.Extensions.Toolkit;

namespace DockPulse.Pages;

/// <summary>
/// The Calendar card for one week, the week buttons, and today's date in all three calendars.
/// The Dock panel also shows the whole month beside it.
/// </summary>
internal sealed partial class CalendarPage : ContentPage, IDisposable
{
    private readonly CalendarService _service;
    private readonly CalendarSettingsPage _settingsPage;
    private readonly bool _inDock;
    private readonly Details? _month; // right side of the Dock panel
    private readonly object _stateLock = new();

    private int _weekOffset;
    private IContent[] _cachedContent;
    private int _refreshQueued;
    private int _isRefreshing;

    /// <param name="inDock">True for the page the Dock band opens, false for the one in the Command Palette window.</param>
    public CalendarPage(CalendarService service, CalendarSettingsPage settingsPage, bool inDock)
    {
        _service = service;
        _settingsPage = settingsPage;
        _inDock = inDock;

        Id = inDock ? "com.dockpulse.page.calendar.dock" : "com.dockpulse.page.calendar";
        Name = "Calendar";
        Title = "Calendar";
        Icon = new IconInfo("\uE787");

        if (inDock)
        {
            // The Dock panel's page column has a fixed width; a details pane beside it makes the panel wider
            Details = _month = DockPulseHelpers.CreateDetails(string.Empty, string.Empty, inDock);
        }

        _cachedContent = [new MarkdownContent(BuildSummary(DateTime.Today))];
        _service.Changed += RequestRefresh;
        RequestRefresh();
    }

    public override IContent[] GetContent()
    {
        lock (_stateLock)
        {
            return _cachedContent;
        }
    }

    /// <summary>Opens on this week again (the band calls this before showing the page).</summary>
    public void ResetToToday() => MoveWeeks(0);

    private void MoveWeeks(int delta)
    {
        lock (_stateLock)
        {
            _weekOffset = delta == 0 ? 0 : _weekOffset + delta;
        }

        RequestRefresh();
    }

    private void RequestRefresh()
    {
        Interlocked.Exchange(ref _refreshQueued, 1);
        if (Interlocked.Exchange(ref _isRefreshing, 1) == 0)
        {
            _ = Task.Run(ProcessRefreshLoop);
        }
    }

    private void ProcessRefreshLoop()
    {
        try
        {
            while (Interlocked.Exchange(ref _refreshQueued, 0) == 1)
            {
                try
                {
                    RefreshOnce();
                }
                catch
                {
                    // Keep the last card if drawing fails
                }
            }
        }
        finally
        {
            Interlocked.Exchange(ref _isRefreshing, 0);
            if (Interlocked.CompareExchange(ref _refreshQueued, 0, 0) == 1)
            {
                RequestRefresh();
            }
        }
    }

    private void RefreshOnce()
    {
        int offset;
        lock (_stateLock)
        {
            offset = _weekOffset;
        }

        var today = DateTime.Today;
        var main = _service.Main;
        var weekStart = CalendarService.WeekStart(today).AddDays(offset * 7);
        var mid = weekStart.AddDays(3);
        var midDate = _service.DateIn(main, mid);
        var months = _service.MonthNames(main);
        string monthName = months[midDate.Month - 1];

        var week = new List<CalendarRenderer.WeekDay>(7);
        for (int i = 0; i < 7; i++)
        {
            var d = weekStart.AddDays(i);
            var inMain = _service.DateIn(main, d);
            week.Add(new CalendarRenderer.WeekDay(
                d,
                inMain.Day,
                inMain.Month == midDate.Month,
                d == today,
                d.DayOfWeek.ToString()[..1]));
        }

        var others = new[] { CalendarKind.Gregorian, CalendarKind.Persian, CalendarKind.Qamari }.Where(k => k != main).ToArray();
        var card = new CalendarRenderer.CardData(
            midDate.Year,
            monthName,
            [months[midDate.Month % 12], months[(midDate.Month + 1) % 12], months[(midDate.Month + 2) % 12], months[(midDate.Month + 3) % 12]],
            week,
            CalendarService.ShortLabel(others[0]),
            _service.Format(others[0], today),
            CalendarService.ShortLabel(others[1]),
            _service.Format(others[1], today));

        IContent[] next =
        [
            new MarkdownContent(CardImageStore.Shared.Markdown(
                "Calendar",
                _inDock ? "calendar-week-dock" : "calendar-week",
                () => CalendarRenderer.RenderPng(card, narrow: _inDock))),
            new CalendarControlsForm(offset == 0, HandleAction),
            new MarkdownContent(BuildSummary(today)),
        ];

        lock (_stateLock)
        {
            _cachedContent = next;
        }

        if (_month is not null)
        {
            var month = BuildMonth(main, weekStart, mid, today);
            _month.Body = CardImageStore.Shared.Markdown("Month", "calendar-month", () => CalendarRenderer.RenderMonthPng(month));
        }

        Title = $"Calendar  •  {monthName} {midDate.Year}";
        Commands = BuildCommands(today);
        RaiseItemsChanged(next.Length);
    }

    /// <summary>The month of the main calendar that the shown week belongs to; other months' days stay empty.</summary>
    private CalendarRenderer.MonthData BuildMonth(CalendarKind main, DateTime weekStart, DateTime mid, DateTime today)
    {
        var midDate = _service.DateIn(main, mid);
        var weeks = new List<CalendarRenderer.MonthWeek>(6);
        var start = CalendarService.WeekStart(mid.AddDays(1 - midDate.Day));
        do
        {
            var days = new List<CalendarRenderer.MonthDay>(7);
            for (int i = 0; i < 7; i++)
            {
                var d = start.AddDays(i);
                var inMain = _service.DateIn(main, d);
                days.Add(new CalendarRenderer.MonthDay(inMain.Month == midDate.Month ? inMain.Day : null, d == today));
            }

            weeks.Add(new CalendarRenderer.MonthWeek(start == weekStart, days));
            start = start.AddDays(7);
        }
        while (_service.DateIn(main, start).Month == midDate.Month);

        var letters = Enumerable.Range(0, 7).Select(i => weekStart.AddDays(i).DayOfWeek.ToString()[..1]).ToArray();
        return new CalendarRenderer.MonthData(letters, weeks);
    }

    private string BuildSummary(DateTime today)
    {
        int dayOfYear = today.DayOfYear;
        int daysInYear = DateTime.IsLeapYear(today.Year) ? 366 : 365;
        return
            $"**{CalendarService.LongDate(today)}**  \n" +
            $"{_service.Format(CalendarKind.Persian, today)}  •  {_service.Format(CalendarKind.Qamari, today)}  \n" +
            $"Week {CalendarService.IsoWeek(today)}  •  Day {dayOfYear} of {daysInYear}  •  {daysInYear - dayOfYear} days left this year";
    }

    private IContextItem[] BuildCommands(DateTime today) =>
    [
        new CommandContextItem(new ActionCommand("Previous Week", () => MoveWeeks(-1), new IconInfo("\uE76B"))),
        new CommandContextItem(new ActionCommand("Go to Today", () => MoveWeeks(0), new IconInfo("\uE8D1"))),
        new CommandContextItem(new ActionCommand("Next Week", () => MoveWeeks(1), new IconInfo("\uE76C"))),
        .. BuildMoreCommands(_settingsPage, today),
    ];

    internal static IContextItem[] BuildMoreCommands(CalendarSettingsPage settingsPage, DateTime today) =>
    [
        new CommandContextItem(new CopyTextCommand(CalendarService.IsoDate(today))
        {
            Name = $"Copy Date ({CalendarService.IsoDate(today)})",
            Icon = new IconInfo("\uE8C8"),
        }),
        new CommandContextItem(new CopyTextCommand(CalendarService.LongDate(today))
        {
            Name = "Copy Long Date",
            Icon = new IconInfo("\uE8C8"),
        }),
        new CommandContextItem(settingsPage)
        {
            Title = "Calendar Settings",
            Icon = new IconInfo("\uE713"),
        },
    ];

    private CommandResult HandleAction(string actionId)
    {
        switch (actionId)
        {
            case "prev":
                MoveWeeks(-1);
                break;
            case "next":
                MoveWeeks(1);
                break;
            case "today":
                MoveWeeks(0);
                break;
            case "settings":
                return CommandResult.GoToPage(new GoToPageArgs { PageId = _settingsPage.Id });
        }

        return CommandResult.KeepOpen();
    }

    public void Dispose() => _service.Changed -= RequestRefresh;

    private sealed partial class CalendarControlsForm : FormContent
    {
        private readonly Func<string, CommandResult> _onAction;

        public CalendarControlsForm(bool isThisWeek, Func<string, CommandResult> onAction)
        {
            _onAction = onAction;
            string todayStyle = isThisWeek ? ",\n                        \"style\": \"positive\"" : string.Empty;

            TemplateJson = $$"""
            {
                "$schema": "http://adaptivecards.io/schemas/adaptive-card.json",
                "type": "AdaptiveCard",
                "version": "1.5",
                "body": [],
                "actions": [
                    {
                        "type": "Action.Submit",
                        "title": "Previous",
                        "data": { "action": "prev" }
                    },
                    {
                        "type": "Action.Submit",
                        "title": "Today",
                        "data": { "action": "today" }{{todayStyle}}
                    },
                    {
                        "type": "Action.Submit",
                        "title": "Next",
                        "data": { "action": "next" }
                    },
                    {
                        "type": "Action.Submit",
                        "title": "Settings",
                        "data": { "action": "settings" }
                    }
                ]
            }
            """;
        }

        public override ICommandResult SubmitForm(string inputs, string data)
        {
            string? action = ExtractAction(data) ?? ExtractAction(inputs);
            return action is not null ? _onAction(action) : CommandResult.KeepOpen();
        }

        public override CommandResult SubmitForm(string payload)
        {
            string? action = ExtractAction(payload);
            return action is not null ? _onAction(action) : CommandResult.KeepOpen();
        }

        private static string? ExtractAction(string? json)
        {
            if (string.IsNullOrWhiteSpace(json))
            {
                return null;
            }

            try
            {
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                if (root.ValueKind == JsonValueKind.String)
                {
                    return root.GetString();
                }

                if (DockPulseHelpers.TryReadString(root, "action", out var action) && !string.IsNullOrWhiteSpace(action))
                {
                    return action;
                }
            }
            catch
            {
                // Ignore malformed payloads
            }

            return null;
        }
    }
}
