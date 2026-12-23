using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading.Tasks;
using DockPulse.Commands;
using DockPulse.Helpers;
using DockPulse.Services;
using Microsoft.CommandPalette.Extensions;
using Microsoft.CommandPalette.Extensions.Toolkit;

namespace DockPulse.Pages;

internal sealed partial class NetworkUsagePage : ListPage, IDisposable
{
    private readonly NetworkUsageService _service;
    private readonly NetworkDashboardPage _dashboardPage;
    private readonly object _itemsLock = new();
    private readonly bool _inDock;
    private NetworkUsageSnapshot? _snapshot;
    private IListItem[]? _items; // built when the page is shown, so charts aren't drawn while nobody looks

    public Action? OnManualRefresh { get; set; }

    public static IconInfo CreateNetworkLogoIcon() =>
        IconHelpers.FromRelativePaths("Assets\\NetworkUsage-light.png", "Assets\\NetworkUsage-dark.png");

    /// <param name="inDock">True for the page the Dock band opens, false for the one in the Command Palette window.</param>
    public NetworkUsagePage(NetworkUsageService service, NetworkDashboardPage dashboardPage, bool inDock)
    {
        _service = service;
        _dashboardPage = dashboardPage;
        _inDock = inDock;

        Id = inDock ? "com.dockpulse.page.network.dock" : "com.dockpulse.page.network";
        Name = "Network Usage";
        Title = "Network Usage";
        Icon = CreateNetworkLogoIcon();
        PlaceholderText = "Filter network adapters...";
        ShowDetails = true;
    }

    public void UpdateSnapshot(NetworkUsageSnapshot snapshot)
    {
        lock (_itemsLock)
        {
            _snapshot = snapshot;
            _items = null;
        }

        RaiseItemsChanged();
    }

    public override IListItem[] GetItems()
    {
        lock (_itemsLock)
        {
            return _items ??= _snapshot is null ? BuildLoadingItems() : BuildItems(_snapshot);
        }
    }

    private IListItem[] BuildLoadingItems() =>
    [
        new ListItem(new ActionCommand("Refresh Now", TriggerRefresh, new IconInfo("\uE72C")))
        {
            Title = "Loading network usage data...",
            Subtitle = "Reading Windows Data Usage (SRUM) statistics",
            Icon = CreateNetworkLogoIcon(),
        },
    ];

    private IListItem[] BuildItems(NetworkUsageSnapshot snapshot)
    {
        var items = new List<IListItem>();

        string peakHour = NetworkUsageService.FormatPeakHour(snapshot.HourlyToday);
        string peakDay = NetworkUsageService.FormatPeakDay(snapshot.DailyMonth, snapshot.MonthStart);
        ulong dailyAvg = snapshot.TotalMonth / (ulong)Math.Max(1, snapshot.CurrentDay);
        string monthLabel = snapshot.MonthStart.ToString("MMM yyyy", CultureInfo.InvariantCulture);

        string todayChart = ChartMarkdown(
            "Today Hourly Usage",
            "network-today",
            snapshot,
            title: "Today Hourly",
            subtitle: $"SINCE 00:00  |  PEAK: {peakHour.ToUpperInvariant()}",
            buckets: snapshot.HourlyToday,
            activeBucketIndex: snapshot.CurrentHour);

        string monthChart = ChartMarkdown(
            "Monthly Daily Usage",
            "network-month",
            snapshot,
            title: $"{monthLabel} Daily",
            subtitle: $"PEAK: {peakDay.ToUpperInvariant()}  |  AVG: {NetworkUsageService.FormatBytes(dailyAvg)}/DAY",
            buckets: snapshot.DailyMonth,
            activeBucketIndex: snapshot.CurrentDay - 1);

        var todayDetails = DockPulseHelpers.CreateDetails(
            "Today (Hourly Usage)",
            $"{todayChart}\n\n" +
            $"**Total:** {NetworkUsageService.FormatBytes(snapshot.TotalToday)}  \n" +
            $"**Download:** {NetworkUsageService.FormatBytes(snapshot.TotalReceivedToday)}  •  " +
            $"**Upload:** {NetworkUsageService.FormatBytes(snapshot.TotalSentToday)}  \n" +
            $"**Peak Hour:** {peakHour}  \n" +
            $"_Updated at {snapshot.UpdatedAt.ToString("HH:mm:ss", CultureInfo.InvariantCulture)}_",
            _inDock);

        var monthDetails = DockPulseHelpers.CreateDetails(
            $"{monthLabel} (Daily Usage)",
            $"{monthChart}\n\n" +
            $"**Total:** {NetworkUsageService.FormatBytes(snapshot.TotalMonth)}  \n" +
            $"**Download:** {NetworkUsageService.FormatBytes(snapshot.TotalReceivedMonth)}  •  " +
            $"**Upload:** {NetworkUsageService.FormatBytes(snapshot.TotalSentMonth)}  \n" +
            $"**Daily Average:** {NetworkUsageService.FormatBytes(dailyAvg)}  •  " +
            $"**Peak Day:** {peakDay}",
            _inDock);

        items.Add(new ListItem(OpenDashboardCommand(NetworkDashboardPage.DashboardRange.Today))
        {
            Title = $"Today (since 00:00): {NetworkUsageService.FormatBytes(snapshot.TotalToday)}",
            Subtitle = $"↓ {NetworkUsageService.FormatBytes(snapshot.TotalReceivedToday)}   •   ↑ {NetworkUsageService.FormatBytes(snapshot.TotalSentToday)}",
            Icon = new IconInfo("\uE88A"),
            Tags = [new Tag("Today")],
            Details = todayDetails,
            MoreCommands =
            [
                new CommandContextItem(new ActionCommand("Refresh Now", TriggerRefresh, new IconInfo("\uE72C"))),
            ],
        });

        items.Add(new ListItem(OpenDashboardCommand(NetworkDashboardPage.DashboardRange.Month))
        {
            Title = $"This Month ({monthLabel}): {NetworkUsageService.FormatBytes(snapshot.TotalMonth)}",
            Subtitle = $"↓ {NetworkUsageService.FormatBytes(snapshot.TotalReceivedMonth)}   •   ↑ {NetworkUsageService.FormatBytes(snapshot.TotalSentMonth)}",
            Icon = new IconInfo("\uE787"),
            Tags = [new Tag("Month")],
            Details = monthDetails,
            MoreCommands =
            [
                new CommandContextItem(new ActionCommand("Refresh Now", TriggerRefresh, new IconInfo("\uE72C"))),
            ],
        });

        foreach (var adapter in snapshot.Adapters)
        {
            var tags = new List<ITag>
            {
                new Tag($"Today: {NetworkUsageService.FormatBytes(adapter.TotalToday)}"),
                new Tag($"Mo: {NetworkUsageService.FormatBytes(adapter.TotalMonth)}"),
            };

            if (adapter.IsActiveInternet)
            {
                tags.Insert(0, new Tag("Active"));
            }

            string adapterPeakDay = NetworkUsageService.FormatPeakDay(adapter.DailyMonth, snapshot.MonthStart);
            string adapterChart = ChartMarkdown(
                $"{adapter.ProfileName} Monthly Usage",
                $"network-adapter-{items.Count}",
                snapshot,
                title: $"{TruncateChartTitle(adapter.ProfileName, 14)} ({monthLabel})",
                subtitle: $"TODAY: {NetworkUsageService.FormatBytes(adapter.TotalToday)}  |  PEAK: {adapterPeakDay.ToUpperInvariant()}",
                buckets: adapter.DailyMonth,
                activeBucketIndex: snapshot.CurrentDay - 1);

            items.Add(new ListItem(new OpenUriCommand("Open Data Usage Settings", "ms-settings:datausage", CreateNetworkLogoIcon()))
            {
                Title = adapter.ProfileName,
                Subtitle = $"Today ↓{NetworkUsageService.FormatBytes(adapter.ReceivedToday)} ↑{NetworkUsageService.FormatBytes(adapter.SentToday)}  |  Month ↓{NetworkUsageService.FormatBytes(adapter.ReceivedMonth)} ↑{NetworkUsageService.FormatBytes(adapter.SentMonth)}",
                Icon = new IconInfo(adapter.IsActiveInternet ? "\uE701" : "\uE839"),
                Tags = [.. tags],
                Details = DockPulseHelpers.CreateDetails(
                    adapter.ProfileName,
                    $"{adapterChart}\n\n" +
                    $"**Today:** {NetworkUsageService.FormatBytes(adapter.TotalToday)} " +
                    $"(↓ {NetworkUsageService.FormatBytes(adapter.ReceivedToday)} • ↑ {NetworkUsageService.FormatBytes(adapter.SentToday)})  \n" +
                    $"**This Month:** {NetworkUsageService.FormatBytes(adapter.TotalMonth)} " +
                    $"(↓ {NetworkUsageService.FormatBytes(adapter.ReceivedMonth)} • ↑ {NetworkUsageService.FormatBytes(adapter.SentMonth)})  \n" +
                    $"**Peak Day:** {adapterPeakDay}",
                    _inDock),
                MoreCommands =
                [
                    new CommandContextItem(new ActionCommand("Refresh Now", TriggerRefresh, new IconInfo("\uE72C"))),
                ],
            });
        }

        items.Add(new ListItem(new ActionCommand("Refresh Now", TriggerRefresh, new IconInfo("\uE72C")))
        {
            Title = "Refresh Network Usage",
            Subtitle = $"Last updated at {snapshot.UpdatedAt.ToString("HH:mm:ss", CultureInfo.InvariantCulture)}",
            Icon = new IconInfo("\uE72C"),
            Details = todayDetails,
        });

        items.Add(new ListItem(new OpenUriCommand("Open Windows Data Usage", "ms-settings:datausage", new IconInfo("\uE713")))
        {
            Title = "Open Windows Data Usage Settings",
            Subtitle = "View per-app usage breakdown in Windows Settings",
            Icon = new IconInfo("\uE713"),
            Details = monthDetails,
        });

        return [.. items];
    }

    private static string ChartMarkdown(
        string altText,
        string card,
        NetworkUsageSnapshot snapshot,
        string title,
        string subtitle,
        IReadOnlyList<UsageBucket> buckets,
        int activeBucketIndex) =>
        CardImageStore.Shared.Markdown(
            altText,
            card,
            () => NetworkChartRenderer.RenderBarChartPng(
                title, subtitle, buckets, activeBucketIndex, isDarkTheme: true, width: 446, height: 220, scale: 2),
            version: snapshot.UpdatedAt.Ticks.ToString(CultureInfo.InvariantCulture));

    private ActionCommand OpenDashboardCommand(NetworkDashboardPage.DashboardRange range) =>
        new(
            "Open Dashboard",
            () => _dashboardPage.ShowRange(range),
            new IconInfo("\uE9D2"),
            result: CommandResult.GoToPage(new GoToPageArgs { PageId = _dashboardPage.Id }));

    private static string TruncateChartTitle(string value, int maxLen) =>
        value.Length <= maxLen ? value : value[..maxLen].TrimEnd();

    private void TriggerRefresh()
    {
        if (OnManualRefresh is not null)
        {
            OnManualRefresh();
            return;
        }

        _ = RefreshAsync();
    }

    public async Task RefreshAsync()
    {
        IsLoading = true;
        try
        {
            var latest = await _service.GetUsageAsync().ConfigureAwait(false);
            _dashboardPage.UpdateSnapshot(latest);
            UpdateSnapshot(latest);
        }
        finally
        {
            IsLoading = false;
        }
    }

    public void Dispose()
    {
    }
}
