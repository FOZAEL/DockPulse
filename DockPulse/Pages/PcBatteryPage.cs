using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using DockPulse.Commands;
using DockPulse.Helpers;
using DockPulse.Services;
using Microsoft.CommandPalette.Extensions;
using Microsoft.CommandPalette.Extensions.Toolkit;

namespace DockPulse.Pages;

/// <summary>Health, capacity history and charge of the battery in this PC.</summary>
internal sealed partial class PcBatteryPage : ListPage, IDisposable
{
    private const string SettingsUri = "ms-settings:powersleep";
    private const string OpenSettings = "Open Power & Battery Settings";

    // Fewer days than this say nothing about wear
    private const int MinHistoryDays = 28;

    private readonly PcBatteryService _service;
    private readonly bool _inDock;

    /// <param name="service">Reads the battery.</param>
    /// <param name="inDock">True for the page the Dock band opens, false for the one in the Command Palette window.</param>
    public PcBatteryPage(PcBatteryService service, bool inDock)
    {
        _service = service;
        _inDock = inDock;

        Id = inDock ? "com.dockpulse.page.pcbattery.dock" : "com.dockpulse.page.pcbattery";
        Name = "PC Battery";
        Title = "PC Battery";
        Icon = new IconInfo("\uE7F8");
        PlaceholderText = "Filter battery details...";
        ShowDetails = true;

        _service.Changed += OnChanged;
    }

    /// <summary>80% or more of the original capacity is good; below 60% the battery should be replaced.</summary>
    /// <returns>Null when the battery doesn't report its capacity.</returns>
    public static (int Percent, string Text, TagTone Tone)? GetHealth(PcBatteryReading battery)
    {
        if (battery is not { FullWh: { } full, DesignWh: { } design })
        {
            return null;
        }

        int percent = ToPercent(full * 100 / design);
        return percent >= 80 ? (percent, "Good", TagTone.Ok)
            : percent >= 60 ? (percent, "Worn", TagTone.Warn)
            : (percent, "Replace soon", TagTone.Danger);
    }

    public static string DescribeState(PcBatteryReading battery) =>
        battery.Watts > 0 ? "Charging" : battery.PluggedIn ? "Plugged in" : "On battery";

    public static string FormatTime(int minutes) => minutes >= 60
        ? string.Create(CultureInfo.InvariantCulture, $"{minutes / 60}h {minutes % 60:00}m")
        : string.Create(CultureInfo.InvariantCulture, $"{minutes}m");

    private void OnChanged() => RaiseItemsChanged();

    public override IListItem[] GetItems()
    {
        var snapshot = _service.GetSnapshot();
        var items = new List<IListItem>();
        if (snapshot.Battery is { } battery)
        {
            string lastChecked = $"_Last checked at {snapshot.At.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture)}_";
            if (GetHealth(battery) is { } health)
            {
                items.Add(BuildHealthItem(battery, health, snapshot.Report?.Cycles ?? 0, lastChecked));
                if (snapshot.Report is { Points.Count: > 0 } report)
                {
                    items.Add(BuildCapacityItem(report, battery, health, snapshot.At));
                }

                items.Add(BuildChargeItem(battery, lastChecked));
            }
            else
            {
                items.Add(BuildChargeItem(battery, lastChecked));
                items.Add(CreateItem("\uE95E", "Battery Health", "This battery doesn't report its health"));
            }

            items.Add(new ListItem(CreateRefreshCommand())
            {
                Icon = new IconInfo("\uE72C"),
                Title = "Refresh Battery Details",
                Subtitle = "Read the battery again now",
            });
        }
        else
        {
            items.Add(new ListItem(CreateRefreshCommand())
            {
                Icon = new IconInfo("\uE7F8"),
                Title = "No battery found in this PC",
                Subtitle = "This band is for laptops and tablets",
            });
        }

        items.Add(new ListItem(new OpenUriCommand(OpenSettings, SettingsUri, new IconInfo("\uE713")))
        {
            Icon = new IconInfo("\uE713"),
            Title = "Power & Battery Settings",
            Subtitle = "Open Windows Settings",
        });

        DockPulseHelpers.KeepDetailsOpen(items);
        return [.. items];
    }

    private ListItem BuildHealthItem(PcBatteryReading battery, (int Percent, string Text, TagTone Tone) health, int cycles, string lastChecked)
    {
        string now = FormatEnergy(battery.FullWh!.Value), whenNew = FormatEnergy(battery.DesignWh!.Value);
        var facts = new List<CardFact> { new("Holds now", now), new("When new", whenNew) };
        if (cycles > 0)
        {
            facts.Add(new CardFact("Charge cycles", cycles.ToString("N0", CultureInfo.InvariantCulture)));
        }

        facts.Add(new CardFact("Status", health.Text, health.Tone));
        var ring = new CardRing(health.Percent, string.Create(CultureInfo.InvariantCulture, $"{health.Percent}%"), "HEALTH", health.Tone);
        string card = CardImageStore.Shared.Markdown(
            "Battery Health",
            "pcbattery-health",
            () => PcCardRenderer.RenderRingPng("BATTERY HEALTH", health.Text.ToUpperInvariant(), ring, facts),
            $"{ring}|{string.Join('|', facts)}");

        return CreateItem(
            "\uE95E",
            "Battery Health",
            $"Holds {FormatNumber(battery.FullWh.Value)} of {whenNew}",
            [DockPulseHelpers.CreateTag($"{health.Percent}%"), DockPulseHelpers.CreateTag(health.Text, health.Tone)],
            $"{card}\n\nYour battery holds **{health.Percent}%** of what it held when it was new.  \n{lastChecked}");
    }

    private ListItem BuildCapacityItem(
        PcBatteryReport report,
        PcBatteryReading battery,
        (int Percent, string Text, TagTone Tone) health,
        DateTimeOffset at)
    {
        // The reading on screen ends the line
        var points = report.Points.Where(p => p.At < at).ToList();
        points.Add(new CapacityPoint(at, Math.Min(100, battery.FullWh!.Value * 100 / battery.DesignWh!.Value)));

        double days = (at - points[0].At).TotalDays;
        bool hasHistory = days >= MinHistoryDays;
        int lost = Math.Max(0, ToPercent(points[0].Percent) - health.Percent);
        string note = !hasHistory ? "WINDOWS ADDS A POINT EVERY WEEK"
            : (lost > 0 ? $"LOST {lost}% IN " : "NO LOSS IN ") + FormatSpan((int)Math.Round(days / 30.4)).ToUpperInvariant();
        string card = CardImageStore.Shared.Markdown(
            "Capacity History",
            "pcbattery-capacity",
            () => PcCardRenderer.RenderCapacityPng(points, health.Percent, health.Tone, hasHistory, note),
            string.Create(CultureInfo.InvariantCulture, $"{at.ToLocalTime():yyyy-MM-dd}|{points.Count}|{points[^1].Percent:F1}|{note}"));

        return CreateItem(
            "\uE9D2",
            "Capacity History",
            $"Since {points[0].At.ToLocalTime().ToString("MMM yyyy", CultureInfo.InvariantCulture)}",
            [DockPulseHelpers.CreateTag(!hasHistory ? "Just started" : lost > 0 ? $"Lost {lost}%" : "No loss")],
            $"{card}\n\nHow much a full charge holds, compared with a new battery.  \n_From the battery report Windows keeps_");
    }

    private ListItem BuildChargeItem(PcBatteryReading battery, string lastChecked)
    {
        bool charging = battery.Watts > 0;
        string power = DescribePower(battery);
        string time = battery.Minutes is not { } minutes ? string.Empty
            : charging ? $"Full in {FormatTime(minutes)}"
            : $"{FormatTime(minutes)} left";
        CardFact[] facts =
        [
            new("Power", battery.Watts != 0 ? $"{Math.Abs(battery.Watts)} W {(charging ? "in" : "out")}" : battery.PluggedIn ? "Idle" : "Unknown"),
            new("Time", time.Length > 0 ? time : battery.PluggedIn && !charging ? "Not needed" : "Unknown"),
            new("In the battery", battery is { FullWh: { } full, DesignWh: not null } ? FormatEnergy(full * battery.Percent / 100) : "Unknown"),
        ];
        string state = DescribeState(battery).ToUpperInvariant();
        string card = CardImageStore.Shared.Markdown(
            "Charge Now",
            "pcbattery-charge",
            () => PcCardRenderer.RenderChargePng(battery.Percent, charging, state, facts),
            $"{battery.Percent}|{state}|{string.Join<CardFact>('|', facts)}");

        string note = battery is { PluggedIn: true, Watts: 0, Percent: < 95 }
            ? "_Your PC may hold the charge here to protect the battery_"
            : lastChecked;
        var tone = charging ? TagTone.Ok : battery is { Percent: <= 20, PluggedIn: false } ? TagTone.Danger : TagTone.Default;
        return CreateItem(
            "\uE945",
            "Charge Now",
            power,
            [DockPulseHelpers.CreateTag($"{battery.Percent}%", tone)],
            $"{card}\n\n**{power}**{(time.Length > 0 ? $"  •  {time}" : string.Empty)}  \n{note}");
    }

    private ListItem CreateItem(string glyph, string title, string subtitle, ITag[]? tags = null, string? body = null) =>
        new(new OpenUriCommand(OpenSettings, SettingsUri, new IconInfo("\uE713")))
        {
            Icon = new IconInfo(glyph),
            Title = title,
            Subtitle = subtitle,
            Tags = tags ?? [],
            Details = body is null ? null : DockPulseHelpers.CreateDetails(title, body, _inDock),
            MoreCommands = [new CommandContextItem(CreateRefreshCommand())],
        };

    private ActionCommand CreateRefreshCommand() => new("Refresh Now", _service.RefreshNow, new IconInfo("\uE72C"));

    private static string DescribePower(PcBatteryReading battery) => battery switch
    {
        { Watts: > 0 } => $"Charging at {battery.Watts} W",
        { Watts: < 0, PluggedIn: true } => $"Plugged in, but using {-battery.Watts} W of battery",
        { Watts: < 0 } => $"On battery, using {-battery.Watts} W",
        { PluggedIn: true } => "Plugged in, not charging",
        _ => "On battery",
    };

    private static string FormatSpan(int months) =>
        months >= 24 ? $"{(int)Math.Round(months / 12d, MidpointRounding.AwayFromZero)} years" : months == 1 ? "1 month" : $"{months} months";

    private static int ToPercent(double value) => (int)Math.Min(100, Math.Round(value, MidpointRounding.AwayFromZero));

    private static string FormatNumber(double wattHours) => wattHours.ToString("F1", CultureInfo.InvariantCulture);

    private static string FormatEnergy(double wattHours) => $"{FormatNumber(wattHours)} Wh";

    public void Dispose() => _service.Changed -= OnChanged;
}
