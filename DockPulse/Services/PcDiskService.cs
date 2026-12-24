using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using DockPulse.Helpers;

namespace DockPulse.Services;

/// <summary>One drive letter. Sizes are in bytes.</summary>
internal sealed record PcDrive(string Letter, string Label, long Size, long Free, int Disk)
{
    public int UsedPercent => (int)Math.Floor(((1 - (Free / (double)Size)) * 100) + 0.5);

    public string Title => Label.Length == 0 ? Letter : $"{Letter} {Label}";
}

/// <summary>One physical disk. Everything it doesn't report is null.</summary>
/// <param name="Size">The size on the box, such as "2 TB".</param>
/// <param name="LifeLeft">Percent of the writes it is made for that are left.</param>
internal sealed record PcDisk(
    int Number,
    string Name,
    string Size,
    string Kind,
    bool? Healthy,
    int? Temperature,
    int? LifeLeft,
    double? WrittenTb,
    long? Hours,
    long? Errors)
{
    public string Title => $"{Name} {Size}".TrimEnd();
}

internal sealed record PcDiskSnapshot(IReadOnlyList<PcDrive> Drives, IReadOnlyList<PcDisk> Disks, DateTimeOffset At);

/// <summary>
/// Reads the free space of the drives in this PC and the health of the disks they are on.
/// Nothing is read until the band is shown or its page is opened.
/// </summary>
internal sealed partial class PcDiskService : IDisposable
{
    private const string SectionName = "pcDisks";

    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan DiskInterval = TimeSpan.FromMinutes(10);

    private readonly object _lock = new();
    private readonly object _readLock = new();
    private Timer? _timer;
    private bool _disposed;
    private string? _pinnedLetter;
    private DateTimeOffset _disksReadAt = DateTimeOffset.MinValue;

    public PcDiskService()
    {
        if (SettingsStore.GetSection(SectionName) is { } section &&
            SettingsStore.TryGetString(section, "pinned", out string letter) &&
            letter.Length > 0)
        {
            _pinnedLetter = letter;
        }
    }

    /// <summary>Raised after every reading and when the pin changes.</summary>
    public event Action? Changed;

    /// <summary>The newest reading, or null before the first one.</summary>
    public PcDiskSnapshot? Snapshot { get; private set; }

    public void EnsureStarted()
    {
        lock (_lock)
        {
            if (!_disposed)
            {
                _timer ??= new Timer(_ => Refresh(forceDisks: false), null, TimeSpan.Zero, Interval);
            }
        }
    }

    public void RefreshNow() => Task.Run(() => Refresh(forceDisks: true));

    /// <summary>The newest reading; the first call waits for it, which takes a few milliseconds.</summary>
    public PcDiskSnapshot GetSnapshot()
    {
        EnsureStarted();
        if (Snapshot is { } snapshot)
        {
            return snapshot;
        }

        lock (_readLock)
        {
            return Snapshot ??= Read(forceDisks: true);
        }
    }

    /// <summary>The drive on the Dock: the pinned one while it is connected, else the fullest.</summary>
    public (PcDrive? Drive, bool Pinned) ResolveDrive(IReadOnlyList<PcDrive> drives)
    {
        var pinned = drives.FirstOrDefault(d => d.Letter == _pinnedLetter);
        return (pinned ?? drives.OrderByDescending(d => d.UsedPercent).FirstOrDefault(), pinned is not null);
    }

    /// <param name="letter">The drive to show on the Dock, or null for the fullest one.</param>
    public void Pin(string? letter)
    {
        _pinnedLetter = letter;
        SettingsStore.SetSection(SectionName, new JsonObject { ["pinned"] = letter ?? string.Empty });
        Changed?.Invoke();
    }

    /// <summary>Three digits like File Explorer: 34.6 GB, 331 GB, 1.18 TB.</summary>
    public static string FormatSize(long bytes)
    {
        double value = bytes / (1024d * 1024 * 1024);
        string unit = "GB";
        if (value >= 1024)
        {
            value /= 1024;
            unit = "TB";
        }

        string format = value >= 100 ? "F0" : value >= 10 ? "F1" : "F2";
        return $"{value.ToString(format, CultureInfo.InvariantCulture)} {unit}";
    }

    private void Refresh(bool forceDisks)
    {
        if (!Monitor.TryEnter(_readLock))
        {
            return;
        }

        try
        {
            Snapshot = Read(forceDisks);
        }
        finally
        {
            Monitor.Exit(_readLock);
        }

        Changed?.Invoke();
    }

    private PcDiskSnapshot Read(bool forceDisks)
    {
        var now = DateTimeOffset.UtcNow;
        var drives = ReadDrives();
        var numbers = drives.Select(d => d.Disk).Distinct().Order().ToList();
        var known = Snapshot?.Disks ?? [];

        bool isDue = forceDisks || (now - _disksReadAt).Duration() >= DiskInterval;
        var disks = new List<PcDisk>();
        foreach (int number in numbers)
        {
            var previous = known.FirstOrDefault(d => d.Number == number);
            if ((isDue || previous is null ? DiskReader.Read(number, previous) : previous) is { } disk)
            {
                disks.Add(disk);
            }
        }

        if (isDue)
        {
            _disksReadAt = now;
        }

        return new PcDiskSnapshot(drives, disks, now);
    }

    private static List<PcDrive> ReadDrives()
    {
        var drives = new List<PcDrive>();
        foreach (var info in DriveInfo.GetDrives())
        {
            try
            {
                // Cloud and SUBST drives look like fixed drives, but aren't on a disk of their own
                string letter = info.Name[..2];
                if (info.DriveType == DriveType.Fixed && info.IsReady && info.TotalSize > 0 && DiskReader.GetDiskNumber(letter) is { } disk)
                {
                    drives.Add(new PcDrive(letter, info.VolumeLabel.Trim(), info.TotalSize, info.AvailableFreeSpace, disk));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Unplugged or locked just now
            }
        }

        return drives;
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            _timer?.Dispose();
        }
    }
}
