using System;
using DockPulse.Commands;
using DockPulse.Pages;
using DockPulse.Services;
using Microsoft.CommandPalette.Extensions.Toolkit;

namespace DockPulse.DockBands;

/// <summary>Shows the health of the battery in this PC, with its charge underneath.</summary>
internal sealed partial class PcBatteryDockBandItem : ListItem, IDisposable
{
    private readonly PcBatteryService _service;
    private readonly bool _initialized;

    public PcBatteryDockBandItem(PcBatteryService service, PcBatteryPage page)
        : base(page)
    {
        _service = service;
        Icon = new IconInfo("\uE7F8");
        Title = "--%";
        Subtitle = "PC Battery";
        MoreCommands =
        [
            new CommandContextItem(new ActionCommand("Refresh Battery Details", _service.RefreshNow, new IconInfo("\uE72C"))),
            new CommandContextItem(new OpenUriCommand("Power & Battery Settings", "ms-settings:powersleep", new IconInfo("\uE713"))),
        ];

        _service.Changed += Refresh;
        _initialized = true;
    }

    // Command Palette reads the title when it shows the band, so the battery isn't read before that
    public override string Title
    {
        get
        {
            if (_initialized)
            {
                _service.EnsureStarted();
            }

            return base.Title;
        }

        set => base.Title = value;
    }

    private void Refresh()
    {
        if (_service.Snapshot is not { } snapshot)
        {
            return;
        }

        if (snapshot.Battery is not { } battery)
        {
            Title = "No battery";
            Subtitle = "PC Battery";
            return;
        }

        string state = battery is { PluggedIn: false, Minutes: { } minutes }
            ? $"{PcBatteryPage.FormatTime(minutes)} left"
            : PcBatteryPage.DescribeState(battery);
        if (PcBatteryPage.GetHealth(battery) is { } health)
        {
            Title = $"{health.Percent}% health";
            Subtitle = $"{battery.Percent}% • {state}";
        }
        else
        {
            Title = $"{battery.Percent}%";
            Subtitle = state;
        }
    }

    public void Dispose()
    {
        _service.Changed -= Refresh;
        _service.Dispose();
    }
}
