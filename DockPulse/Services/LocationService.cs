using System;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DockPulse.Helpers;

namespace DockPulse.Services;

public sealed record PublicIpLocation(
    string Ip,
    int IpVersion,
    string City,
    string Region,
    string Country,
    string CountryCode,
    double Latitude,
    double Longitude,
    string Asn,
    string AsnOrganization,
    string? TimeZoneId,
    string ProviderName = LocationService.SourceName,
    string ProviderUrl = LocationService.SourceUrl);

public sealed record ActiveAdapterInfo(string Name, string LocalIp, bool IsVpn, bool IsWireless);

public sealed record LocationSnapshot(PublicIpLocation? Location, ActiveAdapterInfo? Adapter, DateTime CheckedAt);

/// <summary>
/// Looks up the city and country of the PC's public IP using a resilient multi-provider HTTPS fallback chain
/// (ipwho.is, get.geojs.io, ipapi.co, freeipapi.com): when the network changes, at most every 30 minutes otherwise,
/// with fast retry backoff on transient errors.
/// Nothing is sent until <see cref="EnsureStarted"/> runs, which happens only when the My Location band is
/// shown or its page is opened.
/// </summary>
internal sealed partial class LocationService : IDisposable
{
    public const string SourceName = "ipwho.is";
    public const string SourceUrl = "https://ipwho.is";

    private sealed record LookupProvider(
        string Name,
        string HomeUrl,
        string EndpointUrl,
        Func<string, PublicIpLocation?> Parser);

    private static readonly LookupProvider[] Providers =
    [
        new("ipwho.is", "https://ipwho.is", "https://ipwho.is/", ParseIpWhoIs),
        new("geojs.io", "https://www.geojs.io", "https://get.geojs.io/v1/ip/geo.json", ParseGeoJs),
        new("ipapi.co", "https://ipapi.co", "https://ipapi.co/json/", ParseIpApiCo),
        new("freeipapi.com", "https://freeipapi.com", "https://free.freeipapi.com/api/v1/json/", ParseFreeIpApi),
    ];

    private static readonly TimeSpan PeriodicInterval = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan NetworkChangeDelay = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan PerProviderTimeout = TimeSpan.FromMilliseconds(5500);
    private static readonly TimeSpan[] RetryBackoffs =
    [
        TimeSpan.FromSeconds(10),
        TimeSpan.FromSeconds(30),
        TimeSpan.FromMinutes(2),
        TimeSpan.FromMinutes(5),
    ];

    private static readonly string[] VpnNameHints =
    [
        "vpn", "wireguard", "wintun", "openvpn", "tap-windows", "nordlynx", "mullvad", "proton",
        "anyconnect", "fortinet", "forticlient", "pangp", "globalprotect", "zscaler", "cloudflare warp",
        "warp", "tailscale", "zerotier", "amnezia", "sing-box", "v2ray", "clash", "nekobox",
    ];

    private readonly HttpClient _http;
    private readonly Timer _periodicTimer;
    private readonly Timer _networkChangeTimer;
    private readonly Timer _retryTimer;
    private readonly object _lock = new();
    private LocationSnapshot? _snapshot;
    private int _preferredProviderIndex;
    private int _consecutiveFailures;
    private int _started;
    private int _isRefreshing;
    private int _disposed;

    public event Action? Changed;

    public LocationService()
    {
        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            ConnectTimeout = TimeSpan.FromSeconds(4),
        };
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(12) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("DockPulse/1.0");
        _http.DefaultRequestHeaders.Accept.ParseAdd("application/json");

        _networkChangeTimer = new Timer(_ => _ = RefreshInternalAsync(networkChanged: true, manual: false), null, Timeout.Infinite, Timeout.Infinite);
        _periodicTimer = new Timer(_ => _ = RefreshInternalAsync(networkChanged: false, manual: false), null, Timeout.Infinite, Timeout.Infinite);
        _retryTimer = new Timer(_ => _ = RefreshInternalAsync(networkChanged: false, manual: false), null, Timeout.Infinite, Timeout.Infinite);
    }

    /// <summary>Starts looking up the location (first lookup now, then every 30 minutes and on network changes).</summary>
    public void EnsureStarted()
    {
        if (Interlocked.Exchange(ref _started, 1) == 1)
        {
            return;
        }

        NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
        _periodicTimer.Change(TimeSpan.Zero, PeriodicInterval);
    }

    public LocationSnapshot? GetSnapshot()
    {
        lock (_lock)
        {
            return _snapshot;
        }
    }

    public Task RefreshAsync() => RefreshInternalAsync(networkChanged: false, manual: true);

    private async Task RefreshInternalAsync(bool networkChanged, bool manual)
    {
        EnsureStarted();
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (Interlocked.Exchange(ref _isRefreshing, 1) == 1)
        {
            return;
        }

        try
        {
            var adapter = GetActiveAdapter();
            bool hasNetwork = adapter is not null || NetworkInterface.GetIsNetworkAvailable();
            PublicIpLocation? location = null;

            if (hasNetwork)
            {
                location = await LookupWithFallbackAsync().ConfigureAwait(false);
            }

            bool shouldNotify = true;
            lock (_lock)
            {
                if (location is not null)
                {
                    _consecutiveFailures = 0;
                    _snapshot = new LocationSnapshot(location, adapter, DateTime.Now);
                    ScheduleRetryLocked(Timeout.InfiniteTimeSpan);
                }
                else
                {
                    _consecutiveFailures++;
                    bool sameAdapter = adapter is not null &&
                                       _snapshot?.Adapter is { } prevAdapter &&
                                       string.Equals(prevAdapter.Name, adapter.Name, StringComparison.OrdinalIgnoreCase) &&
                                       string.Equals(prevAdapter.LocalIp, adapter.LocalIp, StringComparison.OrdinalIgnoreCase);

                    // Keep the previous good location across a single transient periodic hiccup while retrying quickly
                    if (!networkChanged && !manual && sameAdapter && _snapshot?.Location is not null && _consecutiveFailures == 1)
                    {
                        shouldNotify = false;
                    }
                    else
                    {
                        _snapshot = new LocationSnapshot(null, adapter, DateTime.Now);
                    }

                    int backoffIdx = Math.Clamp(_consecutiveFailures - 1, 0, RetryBackoffs.Length - 1);
                    ScheduleRetryLocked(RetryBackoffs[backoffIdx]);
                }
            }

            if (shouldNotify)
            {
                RaiseChanged();
            }
        }
        finally
        {
            Interlocked.Exchange(ref _isRefreshing, 0);
        }
    }

    private async Task<PublicIpLocation?> LookupWithFallbackAsync()
    {
        int startIndex = Volatile.Read(ref _preferredProviderIndex);
        int count = Providers.Length;

        for (int offset = 0; offset < count; offset++)
        {
            int idx = (startIndex + offset) % count;
            var provider = Providers[idx];

            try
            {
                using var cts = new CancellationTokenSource(PerProviderTimeout);
                using var response = await _http.GetAsync(provider.EndpointUrl, cts.Token).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    continue;
                }

                string json = await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
                if (provider.Parser(json) is { } parsed)
                {
                    Volatile.Write(ref _preferredProviderIndex, idx);
                    return parsed;
                }
            }
            catch
            {
                // Try the next provider in the chain
            }
        }

        return null;
    }

    private void ScheduleRetryLocked(TimeSpan delay)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        try
        {
            _retryTimer.Change(delay, Timeout.InfiniteTimeSpan);
        }
        catch (ObjectDisposedException)
        {
            // Ignore shutdown race
        }
    }

    private void RaiseChanged()
    {
        try
        {
            Changed?.Invoke();
        }
        catch
        {
            // Ignore subscriber errors
        }
    }

    public static string FormatUtcOffset(string timeZoneId)
    {
        try
        {
            var offset = TimeZoneInfo.FindSystemTimeZoneById(timeZoneId).GetUtcOffset(DateTime.UtcNow);
            string sign = offset < TimeSpan.Zero ? "-" : "+";
            return $"UTC{sign}{Math.Abs(offset.Hours):00}:{Math.Abs(offset.Minutes):00}";
        }
        catch
        {
            return string.Empty;
        }
    }

    public static string FormatPlace(PublicIpLocation location) =>
        string.Join(", ", new[] { location.City, location.Region, location.Country }
            .Where(part => !string.IsNullOrWhiteSpace(part))
            .Distinct(StringComparer.OrdinalIgnoreCase));

    public static string FormatShortPlace(PublicIpLocation location)
    {
        string first = string.IsNullOrWhiteSpace(location.City) ? location.Country : location.City;
        return string.IsNullOrWhiteSpace(location.CountryCode) ? first : $"{first}, {location.CountryCode}";
    }

    public static string GetMapsUrl(PublicIpLocation location) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"https://www.bing.com/maps?cp={location.Latitude:0.####}~{location.Longitude:0.####}&lvl=11");

    private void OnNetworkAddressChanged(object? sender, EventArgs e)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        // Address changes come in bursts while a connection or VPN comes up; look up once it settles
        try
        {
            _networkChangeTimer.Change(NetworkChangeDelay, Timeout.InfiniteTimeSpan);
        }
        catch (ObjectDisposedException)
        {
            // Ignore shutdown race
        }
    }

    private static PublicIpLocation? ParseIpWhoIs(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.TryGetProperty("success", out var ok) && ok.ValueKind == JsonValueKind.False)
        {
            return null;
        }

        if (!DockPulseHelpers.TryReadString(root, "ip", out var ip) || string.IsNullOrWhiteSpace(ip))
        {
            return null;
        }

        DockPulseHelpers.TryReadString(root, "type", out var type);
        DockPulseHelpers.TryReadString(root, "city", out var city);
        DockPulseHelpers.TryReadString(root, "region", out var region);
        DockPulseHelpers.TryReadString(root, "country", out var country);
        DockPulseHelpers.TryReadString(root, "country_code", out var countryCode);

        string asn = string.Empty;
        string org = string.Empty;
        if (root.TryGetProperty("connection", out var conn) && conn.ValueKind == JsonValueKind.Object)
        {
            asn = FormatAsn(ReadStringOrNumber(conn, "asn"));
            if (!DockPulseHelpers.TryReadString(conn, "isp", out org) || string.IsNullOrWhiteSpace(org))
            {
                DockPulseHelpers.TryReadString(conn, "org", out org);
            }
        }

        string? timeZone = null;
        if (root.TryGetProperty("timezone", out var tz) && tz.ValueKind == JsonValueKind.Object &&
            DockPulseHelpers.TryReadString(tz, "id", out var tzId) && !string.IsNullOrWhiteSpace(tzId))
        {
            timeZone = tzId;
        }

        return new PublicIpLocation(
            ip.Trim(),
            DetectIpVersion(ip, type),
            city ?? string.Empty,
            region ?? string.Empty,
            country ?? string.Empty,
            countryCode ?? string.Empty,
            ReadDouble(root, "latitude"),
            ReadDouble(root, "longitude"),
            asn,
            org ?? string.Empty,
            timeZone,
            ProviderName: "ipwho.is",
            ProviderUrl: "https://ipwho.is");
    }

    private static PublicIpLocation? ParseGeoJs(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (!DockPulseHelpers.TryReadString(root, "ip", out var ip) || string.IsNullOrWhiteSpace(ip))
        {
            return null;
        }

        DockPulseHelpers.TryReadString(root, "city", out var city);
        DockPulseHelpers.TryReadString(root, "region", out var region);
        DockPulseHelpers.TryReadString(root, "country", out var country);
        DockPulseHelpers.TryReadString(root, "country_code", out var countryCode);
        DockPulseHelpers.TryReadString(root, "organization_name", out var org);
        DockPulseHelpers.TryReadString(root, "timezone", out var tz);

        return new PublicIpLocation(
            ip.Trim(),
            DetectIpVersion(ip, null),
            city ?? string.Empty,
            region ?? string.Empty,
            country ?? string.Empty,
            countryCode ?? string.Empty,
            ReadDouble(root, "latitude"),
            ReadDouble(root, "longitude"),
            FormatAsn(ReadStringOrNumber(root, "asn")),
            org ?? string.Empty,
            string.IsNullOrWhiteSpace(tz) ? null : tz,
            ProviderName: "geojs.io",
            ProviderUrl: "https://www.geojs.io");
    }

    private static PublicIpLocation? ParseIpApiCo(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.True)
        {
            return null;
        }

        if (!DockPulseHelpers.TryReadString(root, "ip", out var ip) || string.IsNullOrWhiteSpace(ip))
        {
            return null;
        }

        DockPulseHelpers.TryReadString(root, "version", out var version);
        DockPulseHelpers.TryReadString(root, "city", out var city);
        DockPulseHelpers.TryReadString(root, "region", out var region);
        DockPulseHelpers.TryReadString(root, "country_name", out var country);
        DockPulseHelpers.TryReadString(root, "country_code", out var countryCode);
        DockPulseHelpers.TryReadString(root, "org", out var org);
        DockPulseHelpers.TryReadString(root, "timezone", out var tz);

        return new PublicIpLocation(
            ip.Trim(),
            DetectIpVersion(ip, version),
            city ?? string.Empty,
            region ?? string.Empty,
            country ?? string.Empty,
            countryCode ?? string.Empty,
            ReadDouble(root, "latitude"),
            ReadDouble(root, "longitude"),
            FormatAsn(ReadStringOrNumber(root, "asn")),
            org ?? string.Empty,
            string.IsNullOrWhiteSpace(tz) ? null : tz,
            ProviderName: "ipapi.co",
            ProviderUrl: "https://ipapi.co");
    }

    private static PublicIpLocation? ParseFreeIpApi(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (!DockPulseHelpers.TryReadString(root, "ipAddress", out var ip) || string.IsNullOrWhiteSpace(ip))
        {
            return null;
        }

        DockPulseHelpers.TryReadInt(root, "ipVersion", out var ipVersion);
        DockPulseHelpers.TryReadString(root, "cityName", out var city);
        DockPulseHelpers.TryReadString(root, "regionName", out var region);
        DockPulseHelpers.TryReadString(root, "countryName", out var country);
        DockPulseHelpers.TryReadString(root, "countryCode", out var countryCode);
        DockPulseHelpers.TryReadString(root, "asnOrganization", out var asnOrg);

        // timeZones lists every zone of the country, so it only names this location's zone when there is one
        string? timeZone = null;
        if (root.TryGetProperty("timeZones", out var zones) &&
            zones.ValueKind == JsonValueKind.Array &&
            zones.GetArrayLength() == 1 &&
            zones[0].ValueKind == JsonValueKind.String)
        {
            timeZone = zones[0].GetString();
        }

        return new PublicIpLocation(
            ip.Trim(),
            ipVersion == 6 ? 6 : DetectIpVersion(ip, null),
            city ?? string.Empty,
            region ?? string.Empty,
            country ?? string.Empty,
            countryCode ?? string.Empty,
            ReadDouble(root, "latitude"),
            ReadDouble(root, "longitude"),
            FormatAsn(ReadStringOrNumber(root, "asn")),
            asnOrg ?? string.Empty,
            timeZone,
            ProviderName: "freeipapi.com",
            ProviderUrl: "https://freeipapi.com");
    }

    private static int DetectIpVersion(string ip, string? hint)
    {
        if (!string.IsNullOrWhiteSpace(hint) && hint.Contains('6', StringComparison.Ordinal))
        {
            return 6;
        }

        return ip.Contains(':', StringComparison.Ordinal) ? 6 : 4;
    }

    private static string FormatAsn(string raw)
    {
        string trimmed = raw.Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed == "0")
        {
            return string.Empty;
        }

        return trimmed.StartsWith("AS", StringComparison.OrdinalIgnoreCase)
            ? trimmed.ToUpperInvariant()
            : $"AS{trimmed}";
    }

    private static string ReadStringOrNumber(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var value))
        {
            return string.Empty;
        }

        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString() ?? string.Empty,
            JsonValueKind.Number => value.GetRawText(),
            _ => string.Empty,
        };
    }

    private static double ReadDouble(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var value))
        {
            return 0;
        }

        if (value.ValueKind == JsonValueKind.Number)
        {
            return value.GetDouble();
        }

        if (value.ValueKind == JsonValueKind.String &&
            double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed))
        {
            return parsed;
        }

        return 0;
    }

    /// <summary>The adapter Windows routes internet traffic through right now (a VPN tunnel when one is on).</summary>
    private static ActiveAdapterInfo? GetActiveAdapter()
    {
        try
        {
            var interfaces = NetworkInterface.GetAllNetworkInterfaces();

            // Primary: ask Windows routing table for the best interface to 8.8.8.8
            if (GetBestInterface(0x08080808, out uint bestIndex) == 0)
            {
                foreach (var nic in interfaces)
                {
                    if (nic.OperationalStatus != OperationalStatus.Up)
                    {
                        continue;
                    }

                    var props = nic.GetIPProperties();
                    IPv4InterfaceProperties? v4;
                    try
                    {
                        v4 = props.GetIPv4Properties();
                    }
                    catch (NetworkInformationException)
                    {
                        continue;
                    }

                    if (v4 is not null && v4.Index == bestIndex)
                    {
                        return BuildAdapterInfo(nic, props);
                    }
                }
            }

            // Fallback (IPv6-only or virtual tunnel adapters where GetBestInterface doesn't match IPv4 index)
            NetworkInterface? fallback = null;
            foreach (var nic in interfaces)
            {
                if (nic.OperationalStatus != OperationalStatus.Up ||
                    nic.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                    nic.NetworkInterfaceType == NetworkInterfaceType.Tunnel)
                {
                    continue;
                }

                var props = nic.GetIPProperties();
                bool hasGateway = props.GatewayAddresses.Count > 0;
                bool hasIp = props.UnicastAddresses.Any(a =>
                    a.Address.AddressFamily is AddressFamily.InterNetwork or AddressFamily.InterNetworkV6 &&
                    !a.Address.IsIPv6LinkLocal);
                if (!hasIp)
                {
                    continue;
                }

                if (hasGateway || IsVpnAdapter(nic))
                {
                    return BuildAdapterInfo(nic, props);
                }

                fallback ??= nic;
            }

            if (fallback is not null)
            {
                return BuildAdapterInfo(fallback, fallback.GetIPProperties());
            }
        }
        catch
        {
            // Ignore interface enumeration failures
        }

        return null;
    }

    private static ActiveAdapterInfo BuildAdapterInfo(NetworkInterface nic, IPInterfaceProperties props)
    {
        string localIp = props.UnicastAddresses
            .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork)
            .Select(a => a.Address.ToString())
            .FirstOrDefault()
            ?? props.UnicastAddresses
                .Where(a => a.Address.AddressFamily == AddressFamily.InterNetworkV6 && !a.Address.IsIPv6LinkLocal)
                .Select(a => a.Address.ToString())
                .FirstOrDefault()
            ?? string.Empty;

        return new ActiveAdapterInfo(
            nic.Name,
            localIp,
            IsVpnAdapter(nic),
            nic.NetworkInterfaceType == NetworkInterfaceType.Wireless80211);
    }

    private static bool IsVpnAdapter(NetworkInterface nic)
    {
        if (nic.NetworkInterfaceType == NetworkInterfaceType.Ppp)
        {
            return true;
        }

        string haystack = $"{nic.Name} {nic.Description}".ToLowerInvariant();
        return VpnNameHints.Any(hint => haystack.Contains(hint, StringComparison.Ordinal));
    }

    [DllImport("iphlpapi.dll")]
    private static extern uint GetBestInterface(uint dwDestAddr, out uint pdwBestIfIndex);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
        _periodicTimer.Dispose();
        _networkChangeTimer.Dispose();
        _retryTimer.Dispose();
        _http.Dispose();
    }
}
