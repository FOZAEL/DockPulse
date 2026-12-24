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

internal sealed partial class WirelessDevicesPage : ListPage
{
    private readonly WirelessBatteryService _service;
    private readonly bool _inDock;

    public Action? OnManualRefresh { get; set; }

    /// <param name="service">Reads the batteries and keeps their history.</param>
    /// <param name="inDock">True for the page the Dock band opens, false for the one in the Command Palette window.</param>
    public WirelessDevicesPage(WirelessBatteryService service, bool inDock)
    {
        _service = service;
        _inDock = inDock;

        Id = inDock ? "com.dockpulse.page.wireless.dock" : "com.dockpulse.page.wireless";
        Name = "Wireless Devices";
        Title = "Wireless Device Batteries";
        Icon = new IconInfo("\uE702");
        PlaceholderText = "Filter wireless devices...";
        ShowDetails = true;

        _service.PinChanged += OnChanged;
        _service.DevicesScanned += OnChanged;
    }

    private void OnChanged() => RaiseItemsChanged();

    public override IListItem[] GetItems()
    {
        var (devices, scannedAt) = _service.LastScan;
        var now = DateTimeOffset.UtcNow;
        string lastChecked = $"_Last checked at {scannedAt.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture)}_";
        var selection = _service.ResolveSelection(devices);
        bool hasPin = !string.IsNullOrWhiteSpace(selection.PinnedId);
        var items = new List<IListItem>();

        void UnpinToLowest()
        {
            _service.UnpinDevice();
            DockPulseHelpers.ShowInlineToast("Unpinned • Dock shows lowest battery");
        }

        if (selection.PinnedMissing)
        {
            var fallback = selection.Active;
            string pinnedLabel = selection.PinnedName ?? selection.PinnedId ?? "Pinned device";
            var disconnectedMore = new List<IContextItem>();
            if (fallback is not null)
            {
                string fbId = fallback.Id;
                string fbName = fallback.Name;
                disconnectedMore.Add(new CommandContextItem(new ActionCommand(
                    $"Pin {fbName} Instead",
                    () =>
                    {
                        _service.PinDevice(fbId, fbName);
                        DockPulseHelpers.ShowInlineToast($"Pinned {fbName} to Dock");
                    },
                    new IconInfo("\uE718"))));
            }

            disconnectedMore.Add(new CommandContextItem(new ActionCommand("Refresh Battery Levels", TriggerRefresh, new IconInfo("\uE72C"))));
            disconnectedMore.Add(new CommandContextItem(new OpenUriCommand("Open Bluetooth Settings", "ms-settings:bluetooth", new IconInfo("\uE713"))));

            items.Add(new ListItem(new ActionCommand("Unpin (Show Lowest)", UnpinToLowest, new IconInfo("\uE77A")))
            {
                Section = "Dock Selection",
                Icon = new IconInfo("\uE7BA"),
                Title = $"{pinnedLabel} (Disconnected)",
                Subtitle = fallback is not null
                    ? $"Pinned for Dock • Falling back to {fallback.Name} ({fallback.BatteryPercent}% lowest)"
                    : "Pinned for Dock • No other connected devices",
                Tags =
                [
                    DockPulseHelpers.CreateTag("Pinned", TagTone.Warn),
                    DockPulseHelpers.CreateTag("Offline", TagTone.Danger),
                ],
                MoreCommands = [.. disconnectedMore],
            });
        }

        if (devices.Count == 0)
        {
            items.Add(new ListItem(new OpenUriCommand("Open Bluetooth Settings", "ms-settings:bluetooth", new IconInfo("\uE702")))
            {
                Section = selection.PinnedMissing ? "Connected Devices" : string.Empty,
                Title = "No wireless devices with battery reporting found",
                Subtitle = "Connect a Bluetooth/BLE device, Logitech LIGHTSPEED/Bolt/Unifying device, or Xbox controller",
                Icon = new IconInfo("\uE702"),
            });
        }
        else
        {
            items.Add(BuildAllDevicesItem(devices, selection, lastChecked));
            foreach (var device in devices)
            {
                bool isPinned = string.Equals(device.Id, selection.PinnedId, StringComparison.OrdinalIgnoreCase);
                bool isFallback = selection.PinnedMissing &&
                                  selection.Active is not null &&
                                  string.Equals(device.Id, selection.Active.Id, StringComparison.OrdinalIgnoreCase);
                bool isAutoLowest = !hasPin &&
                                    selection.Active is not null &&
                                    string.Equals(device.Id, selection.Active.Id, StringComparison.OrdinalIgnoreCase);

                var tags = new List<ITag>
                {
                    DockPulseHelpers.CreateTag(
                        $"{device.BatteryPercent}%",
                        device.IsWiredOrCharging ? TagTone.Ok : device.BatteryPercent <= 20 ? TagTone.Danger : TagTone.Default),
                };

                if (device.IsWiredOrCharging)
                {
                    tags.Add(DockPulseHelpers.CreateTag("Charging", TagTone.Ok));
                }

                if (isPinned && !selection.PinnedMissing)
                {
                    tags.Add(DockPulseHelpers.CreateTag("Pinned in Dock", TagTone.Accent));
                }
                else if (isFallback)
                {
                    tags.Add(DockPulseHelpers.CreateTag("Fallback in Dock", TagTone.Warn));
                }
                else if (isAutoLowest)
                {
                    tags.Add(DockPulseHelpers.CreateTag("In Dock", TagTone.Accent));
                }

                string subtitle = !string.IsNullOrWhiteSpace(device.DetailText)
                    ? $"{device.ConnectionType} • {device.DetailText}"
                    : device.ConnectionType;

                string deviceId = device.Id;
                string deviceName = device.Name;
                bool alreadyPinned = isPinned;

                var deviceMore = new List<IContextItem>();
                if (hasPin)
                {
                    deviceMore.Add(new CommandContextItem(new ActionCommand("Auto: Show Lowest Battery", UnpinToLowest, new IconInfo("\uE77A"))));
                }

                deviceMore.Add(new CommandContextItem(new OpenUriCommand("Open Bluetooth Settings", "ms-settings:bluetooth", new IconInfo("\uE713"))));
                deviceMore.Add(new CommandContextItem(new ActionCommand("Refresh Battery Levels", TriggerRefresh, new IconInfo("\uE72C"))));

                items.Add(new ListItem(alreadyPinned
                    ? new ActionCommand("Unpin (Show Lowest)", UnpinToLowest, new IconInfo("\uE77A"))
                    : new ActionCommand(
                        "Pin to Dock",
                        () =>
                        {
                            _service.PinDevice(deviceId, deviceName);
                            DockPulseHelpers.ShowInlineToast($"Pinned {deviceName} to Dock");
                        },
                        new IconInfo("\uE718")))
                {
                    Section = selection.PinnedMissing ? "Connected Devices" : string.Empty,
                    Title = device.Name,
                    Subtitle = subtitle,
                    Icon = new IconInfo(WirelessBatteryService.GetDeviceGlyph(device.Kind)),
                    Tags = [.. tags],
                    Details = BuildHistoryDetails(device, now, lastChecked),
                    MoreCommands = [.. deviceMore],
                });
            }
        }

        items.Add(new ListItem(new ActionCommand("Refresh Now", TriggerRefresh, new IconInfo("\uE72C")))
        {
            Section = selection.PinnedMissing ? "Actions" : string.Empty,
            Title = "Refresh Battery Levels",
            Subtitle = "Scan all devices now",
            Icon = new IconInfo("\uE72C"),
        });

        items.Add(new ListItem(new OpenUriCommand("Open Bluetooth Settings", "ms-settings:bluetooth", new IconInfo("\uE713")))
        {
            Section = selection.PinnedMissing ? "Actions" : string.Empty,
            Title = "Bluetooth & Devices Settings",
            Subtitle = "Open Windows Settings",
            Icon = new IconInfo("\uE713"),
        });

        DockPulseHelpers.KeepDetailsOpen(items);
        return [.. items];
    }

    private ListItem BuildAllDevicesItem(
        IReadOnlyList<WirelessDeviceBattery> devices,
        ResolvedWirelessSelection selection,
        string lastChecked)
    {
        var lowest = devices[0];
        string card = CardImageStore.Shared.Markdown(
            "All Devices",
            "wireless-all",
            () => BatteryCardRenderer.RenderRingsPng(devices),
            string.Join('\n', devices.Select(DescribeBattery)));
        string dockNote = selection.PinnedMissing ? "fallback" : selection.PinnedId is not null ? "pinned" : "lowest";

        return new ListItem(new ActionCommand("Refresh Now", TriggerRefresh, new IconInfo("\uE72C")))
        {
            Section = selection.PinnedMissing ? "Connected Devices" : string.Empty,
            Icon = new IconInfo("\uE83F"),
            Title = "All Devices",
            Subtitle = $"{devices.Count} connected",
            Tags =
            [
                DockPulseHelpers.CreateTag(
                    $"Lowest {lowest.BatteryPercent}%",
                    lowest.BatteryPercent <= 20 && !lowest.IsWiredOrCharging ? TagTone.Danger : TagTone.Default),
            ],
            Details = DockPulseHelpers.CreateDetails(
                "All Devices",
                $"{card}\n\n**Shown on the Dock:** {selection.Active?.Name} ({dockNote})  \n{lastChecked}",
                _inDock),
        };
    }

    private Details BuildHistoryDetails(WirelessDeviceBattery device, DateTimeOffset now, string lastChecked)
    {
        // Five minutes move the chart by about one pixel, so it isn't drawn again for every scan
        long timeSlot = now.ToUnixTimeSeconds() / 300;
        string card = CardImageStore.Shared.Markdown(
            $"{device.Name} History",
            $"wireless-{device.Id}",
            () => BatteryCardRenderer.RenderHistoryPng(device, _service.GetHistory(device, now), now.ToLocalTime()),
            $"{timeSlot}|{DescribeBattery(device)}");

        string battery = !string.IsNullOrWhiteSpace(device.DetailText) ? device.DetailText : $"{device.BatteryPercent}%";
        string charging = device.IsWiredOrCharging ? " (charging)" : string.Empty;
        return DockPulseHelpers.CreateDetails(
            device.Name,
            $"{card}\n\n**Connection:** {device.ConnectionType}  \n**Battery:** {battery}{charging}  \n{lastChecked}",
            _inDock);
    }

    private static string DescribeBattery(WirelessDeviceBattery device) =>
        $"{device.Name}|{device.Kind}|{device.BatteryPercent}|{device.IsWiredOrCharging}|{device.DetailText}";

    private void TriggerRefresh() => OnManualRefresh?.Invoke();
}
