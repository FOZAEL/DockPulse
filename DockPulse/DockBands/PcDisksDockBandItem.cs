using System;
using System.Collections.Generic;
using System.Linq;
using DockPulse.Commands;
using DockPulse.Pages;
using DockPulse.Services;
using Microsoft.CommandPalette.Extensions;
using Microsoft.CommandPalette.Extensions.Toolkit;

namespace DockPulse.DockBands;

/// <summary>Shows a disk that reports a problem, else the free space of the pinned or fullest drive.</summary>
internal sealed partial class PcDisksDockBandItem : ListItem, IDisposable
{
    private readonly PcDiskService _service;
    private readonly bool _initialized;

    public PcDisksDockBandItem(PcDiskService service, PcDisksPage page)
        : base(page)
    {
        _service = service;
        Icon = new IconInfo("\uEDA2");
        Title = "-- GB";
        Subtitle = "PC Disks";
        MoreCommands = BuildMoreCommands(null, pinned: false);

        _service.Changed += Refresh;
        _initialized = true;
    }

    // Command Palette reads the title when it shows the band, so the disks aren't read before that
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

        var (drive, pinned) = _service.ResolveDrive(snapshot.Drives);
        MoreCommands = BuildMoreCommands(drive, pinned);
        if (snapshot.Disks.FirstOrDefault(d => d.Healthy == false) is { } bad)
        {
            Icon = new IconInfo("\uE7BA");
            Title = "Disk warning";
            Subtitle = bad.Name;
            return;
        }

        Icon = new IconInfo("\uEDA2");
        if (drive is not null)
        {
            Title = $"{PcDiskService.FormatSize(drive.Free)} free";
            Subtitle = $"{drive.Letter} • {drive.UsedPercent}% used";
        }
    }

    private IContextItem[] BuildMoreCommands(PcDrive? drive, bool pinned)
    {
        var items = new List<IContextItem>(4);
        if (pinned)
        {
            items.Add(new CommandContextItem(PcDisksPage.CreateUnpinCommand(_service, "Auto: Show Fullest Drive")));
        }

        if (drive is not null)
        {
            items.Add(new CommandContextItem(PcDisksPage.CreateOpenCommand($"Open {drive.Letter} in File Explorer", drive.Letter)));
        }

        items.Add(new CommandContextItem(new ActionCommand("Refresh Disk Details", _service.RefreshNow, new IconInfo("\uE72C"))));
        items.Add(new CommandContextItem(new OpenUriCommand("Storage Settings", "ms-settings:storagesense", new IconInfo("\uE713"))));
        return [.. items];
    }

    public void Dispose()
    {
        _service.Changed -= Refresh;
        _service.Dispose();
    }
}
