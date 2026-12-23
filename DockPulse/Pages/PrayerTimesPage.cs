using System;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using DockPulse.Commands;
using DockPulse.Helpers;
using DockPulse.Services;
using Microsoft.CommandPalette.Extensions;
using Microsoft.CommandPalette.Extensions.Toolkit;

namespace DockPulse.Pages;

internal sealed partial class PrayerTimesPage : ContentPage
{
    private readonly PrayerTimesService _service;
    private readonly PrayerRegionPickerPage _regionPickerPage;
    private readonly PrayerMethodPickerPage _methodPickerPage;
    private readonly object _stateLock = new();

    private readonly bool _inDock;
    private readonly Details? _todaysTimes; // right side of the Dock panel
    private PrayerScheduleSnapshot? _snapshot;
    private IContent[]? _content; // built when the page is shown, so the dial isn't drawn while nobody looks
    private string? _shown;

    public Action? OnManualRefresh { get; set; }

    /// <param name="inDock">True for the page the Dock band opens, false for the one in the Command Palette window.</param>
    public PrayerTimesPage(
        PrayerTimesService service,
        PrayerRegionPickerPage regionPickerPage,
        PrayerMethodPickerPage methodPickerPage,
        bool inDock)
    {
        _service = service;
        _regionPickerPage = regionPickerPage;
        _methodPickerPage = methodPickerPage;
        _inDock = inDock;

        Id = inDock ? "com.dockpulse.page.prayer.dock" : "com.dockpulse.page.prayer";
        Name = "Prayer Times";
        Icon = new IconInfo("\uE708");

        if (inDock)
        {
            // The Dock panel's page column has a fixed width; a details pane beside it makes the panel wider
            Details = _todaysTimes = DockPulseHelpers.CreateDetails(string.Empty, string.Empty, inDock);
        }

        UpdateSnapshot(_service.GetCurrentSchedule());
    }

    public override IContent[] GetContent()
    {
        lock (_stateLock)
        {
            return _content ??= BuildContent(_snapshot!);
        }
    }

    /// <summary>Called every 30 seconds by the Dock band, and after every settings change.</summary>
    public void UpdateSnapshot(PrayerScheduleSnapshot snapshot)
    {
        string version = DrawnState(snapshot);
        string shown = $"{version}|{snapshot.Method.ShortName}|{snapshot.AsrSchool}|{snapshot.NotificationsEnabled}";
        lock (_stateLock)
        {
            if (shown == _shown)
            {
                return; // same minute, same settings: nothing on the page would change
            }

            _shown = shown;
            _snapshot = snapshot;
            _content = null;
        }

        if (_todaysTimes is not null)
        {
            _todaysTimes.Body = CardImageStore.Shared.Markdown(
                "Today's Times", "prayer-times", () => PrayerTimesCardRenderer.RenderPng(snapshot), version);
        }

        Title = FormatFooterTitle(snapshot);
        Commands = BuildFooterCommands(snapshot);
        RaiseItemsChanged();
    }

    /// <summary>Everything the two cards show; they are drawn again only when this changes.</summary>
    private static string DrawnState(PrayerScheduleSnapshot snapshot) => string.Create(
        CultureInfo.InvariantCulture,
        $"{snapshot.RegionNow:yyyyMMddHHmm}|{snapshot.Region.DisplayName}|{snapshot.UtcOffsetLabel}|{snapshot.CardPrayerName}|{snapshot.NextPrayerTime:HHmm}|{string.Join(',', snapshot.TodayEntries.Select(e => $"{e.Name}{e.Time:HHmm}"))}");

    private IContent[] BuildContent(PrayerScheduleSnapshot snapshot) =>
        BuildContentArray(
            new MarkdownContent(CardImageStore.Shared.Markdown(
                "Prayer Schedule",
                _inDock ? "prayer-dial-dock" : "prayer-dial",
                () => PrayerChartRenderer.RenderScheduleCardPng(snapshot, narrow: _inDock),
                DrawnState(snapshot))),
            snapshot);

    private IContent[] BuildContentArray(IContent scheduleVisual, PrayerScheduleSnapshot snapshot)
    {
        string asrShort = snapshot.AsrSchool == AsrJuristicSchool.Hanafi ? "Hanafi" : "Standard";
        bool notifOn = snapshot.NotificationsEnabled;

        return
        [
            scheduleVisual,
            new MarkdownContent("**Configuration**"),
            new PrayerConfigRowForm(
                title: $"Region & Timezone: {snapshot.Region.DisplayName}",
                subtitle: $"{snapshot.UtcOffsetLabel}  •  Choose from 60+ cities & timezones worldwide",
                tagText: snapshot.UtcOffsetLabel,
                onSelect: () => CommandResult.GoToPage(new GoToPageArgs { PageId = _regionPickerPage.Id })),
            new PrayerConfigRowForm(
                title: $"Calculation Method: {snapshot.Method.ShortName}",
                subtitle: $"{snapshot.Method.Name}  •  Asr School: {asrShort}",
                tagText: asrShort,
                onSelect: () => CommandResult.GoToPage(new GoToPageArgs { PageId = _methodPickerPage.Id })),
            new PrayerConfigRowForm(
                title: $"Prayer Notifications: {(notifOn ? "On" : "Off")}",
                subtitle: "Send a Windows notification when each prayer time is reached",
                tagText: notifOn ? "Enabled" : "Muted",
                onSelect: () =>
                {
                    _service.ToggleNotifications();
                    return CommandResult.KeepOpen();
                }),
            new PrayerConfigRowForm(
                title: "Refresh Prayer Times",
                subtitle: $"Local region time: {snapshot.RegionNow:ddd, MMM d • HH:mm} ({snapshot.UtcOffsetLabel})",
                tagText: null,
                onSelect: () =>
                {
                    TriggerRefresh();
                    return CommandResult.KeepOpen();
                }),
        ];
    }

    private IContextItem[] BuildFooterCommands(PrayerScheduleSnapshot snapshot)
    {
        string asrShort = snapshot.AsrSchool == AsrJuristicSchool.Hanafi ? "Hanafi" : "Standard";
        bool notifOn = snapshot.NotificationsEnabled;

        return
        [
            new CommandContextItem(_regionPickerPage)
            {
                Title = $"Change Region & Timezone ({snapshot.Region.City} • {snapshot.UtcOffsetLabel})",
                Icon = new IconInfo("\uE707"),
            },
            new CommandContextItem(_methodPickerPage)
            {
                Title = $"Change Calculation Method ({snapshot.Method.ShortName} • {asrShort})",
                Icon = new IconInfo("\uE909"),
            },
            new CommandContextItem(new ActionCommand(
                $"Prayer Notifications ({(notifOn ? "On" : "Off")})",
                () => _service.ToggleNotifications(),
                new IconInfo(notifOn ? "\uEA8F" : "\uE7ED"))),
            new CommandContextItem(new ActionCommand(
                "Send Test Windows Notification",
                () => PrayerTimesService.SendTestNotification(snapshot),
                new IconInfo("\uEA8F"))),
            new CommandContextItem(new ActionCommand(
                "Refresh Prayer Times",
                TriggerRefresh,
                new IconInfo("\uE72C"))),
        ];
    }

    private static string FormatFooterTitle(PrayerScheduleSnapshot snapshot) =>
        $"Prayer Times  •  {snapshot.Region.City}";

    private void TriggerRefresh()
    {
        if (OnManualRefresh is not null)
        {
            OnManualRefresh();
            return;
        }

        UpdateSnapshot(_service.GetCurrentSchedule());
    }
}

internal sealed partial class PrayerConfigRowForm : FormContent
{
    private readonly Func<CommandResult> _onSelect;

    public PrayerConfigRowForm(
        string title,
        string subtitle,
        string? tagText,
        Func<CommandResult> onSelect)
    {
        _onSelect = onSelect;

        string escTitle = JsonEncodedText.Encode(title).ToString();
        string escSubtitle = JsonEncodedText.Encode(subtitle).ToString();

        string tagColumnJson = string.IsNullOrWhiteSpace(tagText)
            ? string.Empty
            : $$"""
              ,
              {
                  "type": "Column",
                  "width": "auto",
                  "verticalContentAlignment": "Center",
                  "items": [
                      {
                          "type": "Container",
                          "style": "emphasis",
                          "items": [
                              {
                                  "type": "TextBlock",
                                  "text": "{{JsonEncodedText.Encode(tagText).ToString()}}",
                                  "size": "Small",
                                  "isSubtle": true
                              }
                          ]
                      }
                  ]
              }
              """;

        TemplateJson = $$"""
        {
            "$schema": "http://adaptivecards.io/schemas/adaptive-card.json",
            "type": "AdaptiveCard",
            "version": "1.5",
            "body": [
                {
                    "type": "Container",
                    "selectAction": {
                        "type": "Action.Submit",
                        "title": "{{escTitle}}"
                    },
                    "items": [
                        {
                            "type": "ColumnSet",
                            "columns": [
                                {
                                    "type": "Column",
                                    "width": "stretch",
                                    "verticalContentAlignment": "Center",
                                    "items": [
                                        {
                                            "type": "TextBlock",
                                            "text": "{{escTitle}}",
                                            "weight": "Bolder",
                                            "wrap": true
                                        },
                                        {
                                            "type": "TextBlock",
                                            "text": "{{escSubtitle}}",
                                            "size": "Small",
                                            "isSubtle": true,
                                            "spacing": "None",
                                            "wrap": true
                                        }
                                    ]
                                }{{tagColumnJson}}
                            ]
                        }
                    ]
                }
            ]
        }
        """;
    }

    public override CommandResult SubmitForm(string payload) => _onSelect();
}
