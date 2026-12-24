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

/// <summary>Free space on every drive, and the health of the disks they are on.</summary>
internal sealed partial class PcDisksPage : ListPage, IDisposable
{
    private readonly PcDiskService _service;
    private readonly bool _inDock;

    /// <param name="service">Reads the drives and disks.</param>
    /// <param name="inDock">True for the page the Dock band opens, false for the one in the Command Palette window.</param>
    public PcDisksPage(PcDiskService service, bool inDock)
    {
        _service = service;
        _inDock = inDock;

        Id = inDock ? "com.dockpulse.page.pcdisks.dock" : "com.dockpulse.page.pcdisks";
        Name = "PC Disks";
        Title = "PC Disks";
        Icon = new IconInfo("\uEDA2");
        PlaceholderText = "Filter drives and disks...";
        ShowDetails = true;

        _service.Changed += OnChanged;
    }

    public static ActionCommand CreateOpenCommand(string name, string letter) => new(
        name,
        () => WorkingFolderService.OpenInExplorer($@"{letter}\"),
        new IconInfo("\uE838"),
        keepOpen: false);

    public static ActionCommand CreateUnpinCommand(PcDiskService service, string name) => new(
        name,
        () =>
        {
            service.Pin(null);
            DockPulseHelpers.ShowInlineToast("Unpinned • Dock shows the fullest drive");
        },
        new IconInfo("\uE77A"));

    private void OnChanged() => RaiseItemsChanged();

    public override IListItem[] GetItems()
    {
        var snapshot = _service.GetSnapshot();
        string lastChecked = $"_Last checked at {snapshot.At.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture)}_";
        var (dockDrive, pinned) = _service.ResolveDrive(snapshot.Drives);

        var items = new List<IListItem>();
        if (dockDrive is not null)
        {
            items.Add(BuildAllDrivesItem(snapshot.Drives, dockDrive, pinned, lastChecked));
            foreach (var drive in snapshot.Drives)
            {
                items.Add(BuildDriveItem(drive, snapshot.Disks.FirstOrDefault(d => d.Number == drive.Disk), drive == dockDrive, pinned, lastChecked));
            }

            foreach (var disk in snapshot.Disks)
            {
                items.Add(BuildDiskItem(disk, snapshot.Drives, lastChecked));
            }
        }

        items.Add(new ListItem(CreateRefreshCommand())
        {
            Icon = new IconInfo("\uE72C"),
            Title = "Refresh Disk Details",
            Subtitle = "Read all disks again now",
        });
        items.Add(new ListItem(CreateStorageCommand())
        {
            Icon = new IconInfo("\uE713"),
            Title = "Storage Settings",
            Subtitle = "Open Windows Settings",
        });

        DockPulseHelpers.KeepDetailsOpen(items);
        return [.. items];
    }

    private ListItem BuildAllDrivesItem(IReadOnlyList<PcDrive> drives, PcDrive dockDrive, bool pinned, string lastChecked)
    {
        string free = PcDiskService.FormatSize(drives.Sum(d => d.Free)), size = PcDiskService.FormatSize(drives.Sum(d => d.Size));
        string card = CardImageStore.Shared.Markdown(
            "All Drives",
            "pcdisks-all",
            () => PcCardRenderer.RenderDrivesPng(drives, $"{free} FREE OF {size}"),
            string.Join('|', drives.Select(d => $"{d.Title}|{PcDiskService.FormatSize(d.Free)}|{PcDiskService.FormatSize(d.Size)}")));
        return new ListItem(CreateRefreshCommand())
        {
            Icon = new IconInfo("\uEDA2"),
            Title = "All Drives",
            Subtitle = $"{free} free of {size}",
            Tags = [DockPulseHelpers.CreateTag(drives.Count == 1 ? "1 drive" : $"{drives.Count} drives")],
            Details = DockPulseHelpers.CreateDetails(
                "All Drives",
                $"{card}\n\n**Shown on the Dock:** {dockDrive.Letter} ({(pinned ? "pinned" : "fullest")})  \n{lastChecked}",
                _inDock),
        };
    }

    private ListItem BuildDriveItem(PcDrive drive, PcDisk? disk, bool onDock, bool pinned, string lastChecked)
    {
        int used = drive.UsedPercent;
        var tone = PcCardRenderer.DriveTone(used);
        string free = PcDiskService.FormatSize(drive.Free), size = PcDiskService.FormatSize(drive.Size);
        bool isPinned = onDock && pinned;

        var tags = new List<ITag> { DockPulseHelpers.CreateTag($"{used}% used", tone) };
        if (onDock)
        {
            tags.Add(DockPulseHelpers.CreateTag(isPinned ? "Pinned in Dock" : "In Dock", TagTone.Accent));
        }

        var facts = new List<CardFact>
        {
            new("Free", free, tone),
            new("Used", PcDiskService.FormatSize(drive.Size - drive.Free)),
            new("Size", size),
        };
        if (disk is not null)
        {
            facts.Add(new CardFact("Disk", disk.Name));
        }

        var ring = new CardRing(used, $"{used}%", "USED", tone == TagTone.Default ? TagTone.Accent : tone);
        string card = CardImageStore.Shared.Markdown(
            $"Drive {drive.Letter}",
            $"pcdisks-drive-{drive.Letter[0]}",
            () => PcCardRenderer.RenderRingPng($"DRIVE {drive.Letter}", drive.Label.ToUpperInvariant(), ring, facts),
            $"{drive.Label}|{ring}|{string.Join('|', facts)}");

        string letter = drive.Letter;
        return new ListItem(isPinned
            ? CreateUnpinCommand(_service, "Unpin (Show Fullest)")
            : new ActionCommand(
                "Pin to Dock",
                () =>
                {
                    _service.Pin(letter);
                    DockPulseHelpers.ShowInlineToast($"Pinned {letter} to Dock");
                },
                new IconInfo("\uE718")))
        {
            Icon = new IconInfo("\uE8B7"),
            Title = drive.Title,
            Subtitle = $"{free} free of {size}",
            Tags = [.. tags],
            Details = DockPulseHelpers.CreateDetails(drive.Title, $"{card}\n\n**Free:** {free} of {size}  \n{lastChecked}", _inDock),
            MoreCommands =
            [
                new CommandContextItem(CreateOpenCommand("Open in File Explorer", letter)),
                new CommandContextItem(CreateStorageCommand()),
                new CommandContextItem(CreateRefreshCommand()),
            ],
        };
    }

    private ListItem BuildDiskItem(PcDisk disk, IReadOnlyList<PcDrive> drives, string lastChecked)
    {
        var inv = CultureInfo.InvariantCulture;
        var (status, statusTone) = disk.Healthy switch
        {
            null => ("Not reported", TagTone.Default),
            true => ("Healthy", TagTone.Ok),
            false => ("Warning", TagTone.Danger),
        };

        var tags = new List<ITag>();
        var facts = new List<CardFact> { new("Health", status, statusTone) };
        if (disk.Temperature is { } temperature)
        {
            var heat = temperature >= 70 ? TagTone.Danger : temperature >= 60 ? TagTone.Warn : TagTone.Default;
            string text = string.Create(inv, $"{temperature} °C");
            tags.Add(DockPulseHelpers.CreateTag(text, heat));
            facts.Add(new CardFact("Temperature", text, heat));
        }

        tags.Add(DockPulseHelpers.CreateTag(status, statusTone));
        if (disk.WrittenTb is { } written)
        {
            facts.Add(new CardFact("Data written", FormatWritten(written)));
        }

        if (disk.Hours is { } hours)
        {
            facts.Add(new CardFact("Powered on", string.Create(inv, $"{hours:N0} hours")));
        }

        if (disk.Errors is > 0 and var errors)
        {
            facts.Add(new CardFact("Errors", errors.ToString("N0", inv), TagTone.Danger));
        }

        if (facts.Count < 3)
        {
            facts.Add(new CardFact("Type", disk.Kind));
            facts.Add(new CardFact("Size", disk.Size));
        }

        var ring = disk.LifeLeft is { } life
            ? new CardRing(life, $"{life}%", "LIFE LEFT", disk.Healthy == true && life <= 10 ? TagTone.Warn : statusTone)
            : new CardRing(100, disk.Healthy switch { null => "?", true => "OK", false => "!" }, "HEALTH", statusTone);
        string card = CardImageStore.Shared.Markdown(
            "Disk Health",
            string.Create(inv, $"pcdisks-disk-{disk.Number}"),
            () => PcCardRenderer.RenderRingPng("DISK HEALTH", disk.Title.ToUpperInvariant(), ring, facts),
            $"{disk.Title}|{ring}|{string.Join('|', facts)}");

        string note = disk switch
        {
            { Healthy: null } => "_This disk doesn't report its health_",
            { Healthy: false } => "**Back up your files soon.** This disk reports a problem.",
            { LifeLeft: { } left } => $"**Life left:** {left}%, from the wear the disk reports",
            { Temperature: null } => "_This disk only reports whether it is healthy_",
            _ => "_This disk only reports its health and temperature_",
        };
        return new ListItem(new OpenUriCommand("Open Disks & Volumes", "ms-settings:disksandvolumes", new IconInfo("\uE713")))
        {
            Icon = new IconInfo("\uE9D9"),
            Title = disk.Title,
            Subtitle = $"{disk.Kind} • {string.Join(", ", drives.Where(d => d.Disk == disk.Number).Select(d => d.Letter))}",
            Tags = [.. tags],
            Details = DockPulseHelpers.CreateDetails(disk.Title, $"{card}\n\n{note}  \n{lastChecked}", _inDock),
            MoreCommands = [new CommandContextItem(CreateRefreshCommand())],
        };
    }

    private static string FormatWritten(double terabytes) =>
        terabytes < 1 ? string.Create(CultureInfo.InvariantCulture, $"{terabytes * 1000:F0} GB")
        : terabytes < 100 ? string.Create(CultureInfo.InvariantCulture, $"{terabytes:F1} TB")
        : string.Create(CultureInfo.InvariantCulture, $"{terabytes:N0} TB");

    private ActionCommand CreateRefreshCommand() => new("Refresh Now", _service.RefreshNow, new IconInfo("\uE72C"));

    private static OpenUriCommand CreateStorageCommand() =>
        new("Open Storage Settings", "ms-settings:storagesense", new IconInfo("\uE713"));

    public void Dispose() => _service.Changed -= OnChanged;
}
