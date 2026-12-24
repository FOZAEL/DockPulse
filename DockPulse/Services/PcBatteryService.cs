using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;
using DockPulse.Helpers;
using Windows.Devices.Power;
using Windows.System.Power;

namespace DockPulse.Services;

/// <summary>One look at this PC's battery (all batteries together, when it has more than one).</summary>
/// <param name="Watts">Above zero while charging, below zero while the battery is being used.</param>
/// <param name="Minutes">Minutes until full or empty, when known.</param>
/// <param name="DesignWh">What a full charge held when the battery was new, when reported.</param>
/// <param name="FullWh">What a full charge holds now, when reported.</param>
internal sealed record PcBatteryReading(int Percent, bool PluggedIn, int Watts, int? Minutes, double? DesignWh, double? FullWh);

/// <summary>What a full charge held at some time, as a share of a new battery.</summary>
internal readonly record struct CapacityPoint(DateTimeOffset At, double Percent);

/// <param name="Points">Oldest first.</param>
/// <param name="Cycles">Charge cycles, or 0 when the battery doesn't report them.</param>
internal sealed record PcBatteryReport(IReadOnlyList<CapacityPoint> Points, int Cycles);

/// <param name="Battery">Null when this PC has no battery.</param>
/// <param name="Report">Null until Windows' battery report was read.</param>
internal sealed record PcBatterySnapshot(PcBatteryReading? Battery, PcBatteryReport? Report, DateTimeOffset At);

/// <summary>
/// Reads the health and charge of the battery in this PC. Nothing is read until the band is shown or its page is opened.
/// </summary>
internal sealed partial class PcBatteryService : IDisposable
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ReportTimeout = TimeSpan.FromSeconds(20);

    // Windows adds at most one entry a day
    private static readonly TimeSpan ReportInterval = TimeSpan.FromHours(12);

    private readonly object _lock = new();
    private readonly object _readLock = new();
    private Timer? _timer;
    private bool _disposed;
    private PcBatteryReport? _report;
    private DateTimeOffset _reportReadAt = DateTimeOffset.MinValue;

    /// <summary>Raised after every reading, also when nothing changed.</summary>
    public event Action? Changed;

    /// <summary>The newest reading, or null before the first one.</summary>
    public PcBatterySnapshot? Snapshot { get; private set; }

    public void EnsureStarted()
    {
        lock (_lock)
        {
            if (_disposed || _timer is not null)
            {
                return;
            }

            _timer = new Timer(_ => Refresh(forceReport: false), null, TimeSpan.Zero, Interval);
            PowerManager.PowerSupplyStatusChanged += OnPowerSupplyChanged;
        }
    }

    public void RefreshNow() => Task.Run(() => Refresh(forceReport: true));

    /// <summary>The newest reading; the first call reads the battery, which takes a few milliseconds.</summary>
    public PcBatterySnapshot GetSnapshot()
    {
        EnsureStarted();
        return Snapshot ?? new PcBatterySnapshot(ReadBattery(), null, DateTimeOffset.UtcNow);
    }

    // The charger was plugged in or out
    private void OnPowerSupplyChanged(object? sender, object e) => Refresh(forceReport: false);

    private void Refresh(bool forceReport)
    {
        if (!Monitor.TryEnter(_readLock))
        {
            return;
        }

        try
        {
            var battery = ReadBattery();
            var now = DateTimeOffset.UtcNow;
            Snapshot = new PcBatterySnapshot(battery, _report, now);
            if (battery is { DesignWh: not null, FullWh: not null } &&
                (forceReport || (now - _reportReadAt).Duration() >= ReportInterval))
            {
                _reportReadAt = now;
                _report = ReadReport() ?? _report;
                Snapshot = new PcBatterySnapshot(battery, _report, now);
            }
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException)
        {
            // Windows' battery service is restarting; the next reading is a minute away
            return;
        }
        finally
        {
            Monitor.Exit(_readLock);
        }

        Changed?.Invoke();
    }

    private static PcBatteryReading? ReadBattery()
    {
        var report = Battery.AggregateBattery.GetReport();
        if (report.Status == BatteryStatus.NotPresent)
        {
            return null;
        }

        var hasPower = GetSystemPowerStatus(out var power);
        double? design = ToWattHours(report.DesignCapacityInMilliwattHours);
        double? full = ToWattHours(report.FullChargeCapacityInMilliwattHours);
        double? left = ToWattHours(report.RemainingCapacityInMilliwattHours);
        int percent = hasPower && power.BatteryLifePercent <= 100
            ? power.BatteryLifePercent
            : left / full is { } share ? (int)Math.Clamp(Math.Round(share * 100), 0, 100) : 0;
        bool pluggedIn = hasPower ? power.AcLineStatus == 1 : report.Status != BatteryStatus.Discharging;
        double watts = (report.ChargeRateInMilliwatts ?? 0) / 1000d;
        int? minutes = GetMinutes(watts, pluggedIn, left, full, hasPower ? power.BatteryLifeTime : -1);
        return new PcBatteryReading(percent, pluggedIn, (int)Math.Round(watts), minutes, design, full);
    }

    /// <summary>Windows' own estimate where it has one, else what the current power means for the rest of the charge.</summary>
    internal static int? GetMinutes(double watts, bool pluggedIn, double? leftWh, double? fullWh, int windowsSeconds)
    {
        if (!pluggedIn && windowsSeconds > 0)
        {
            return windowsSeconds / 60;
        }

        double? hours = watts >= 1 ? (fullWh - leftWh) / watts : watts <= -1 && !pluggedIn ? leftWh / -watts : null;
        return hours is > 0 and < 48 ? (int)Math.Round(hours.Value * 60) : null;
    }

    private static double? ToWattHours(int? milliwattHours) => milliwattHours > 0 ? milliwattHours / 1000d : null;

    /// <summary>Asks Windows for its battery report. It holds one entry a week since Windows was installed.</summary>
    private static PcBatteryReport? ReadReport()
    {
        string? path = null;
        try
        {
            path = Path.Combine(DockPulseHelpers.GetCacheDirectory("battery"), "report.xml");
            string system = Environment.SystemDirectory;
            var run = HiddenProcessRunner.Run(
                Path.Combine(system, "powercfg.exe"),
                ["/batteryreport", "/xml", "/duration", "1", "/output", path],
                system,
                ReportTimeout);
            return run is { Started: true, TimedOut: false, ExitCode: 0 } ? ParseReport(XDocument.Load(path)) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or XmlException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
        finally
        {
            TryDelete(path);
        }
    }

    internal static PcBatteryReport ParseReport(XDocument report)
    {
        var points = new List<CapacityPoint>();
        foreach (var entry in report.Descendants().Where(e => e.Name.LocalName == "HistoryEntry"))
        {
            if (DateTimeOffset.TryParse(entry.Attribute("StartDate")?.Value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) &&
                ToNumber(entry.Attribute("DesignCapacity")?.Value) is > 0 and var design &&
                ToNumber(entry.Attribute("FullChargeCapacity")?.Value) is > 0 and var full)
            {
                points.Add(new CapacityPoint(at, Math.Min(100, full * 100d / design)));
            }
        }

        int cycles = report.Descendants()
            .Where(e => e.Name.LocalName == "Battery")
            .SelectMany(e => e.Elements())
            .Where(e => e.Name.LocalName == "CycleCount")
            .Select(e => ToNumber(e.Value))
            .DefaultIfEmpty(0)
            .Max();
        return new PcBatteryReport([.. points.OrderBy(p => p.At)], cycles);
    }

    private static int ToNumber(string? text) =>
        int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) ? value : 0;

    private static void TryDelete(string? path)
    {
        try
        {
            if (path is not null)
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The next report overwrites it
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            if (_timer is not null)
            {
                PowerManager.PowerSupplyStatusChanged -= OnPowerSupplyChanged;
                _timer.Dispose();
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus
    {
        public byte AcLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public int BatteryLifeTime;
        public int BatteryFullLifeTime;
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemPowerStatus(out SystemPowerStatus status);
}
