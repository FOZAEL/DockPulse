using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using DockPulse.Helpers;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace DockPulse.Services;

public sealed record AnimeEntry(
    int Id,
    string Title,
    string ShortTitle,
    string CoverUrl,
    string AccentColor,
    string Format,
    int DurationMinutes,
    int? TotalEpisodes,
    string Status,
    int? NextEpisode,
    DateTime? NextAirLocal,
    string SiteUrl);

/// <summary>
/// Tracks upcoming episodes for the user's anime list via AniList's free public GraphQL API,
/// plus cached cover thumbnails on disk (.jpg / .png).
/// All cover downloads and WIC decodes run strictly asynchronously on background threads so
/// Command Palette UI calls never block or deadlock.
/// Nothing is sent until <see cref="EnsureStarted"/> runs.
/// </summary>
internal sealed partial class AnimeService : IDisposable
{
    public const string SourceName = "AniList";
    public const string SourceUrl = "https://anilist.co";

    public static readonly AnimeEntry[] QuickPicks =
    [
        new(21, "One Piece", "One Piece", string.Empty, "#d97706", "TV", 24, null, "RELEASING", null, null, "https://anilist.co/anime/21"),
        new(176496, "Solo Leveling Season 2", "Solo Leveling S2", string.Empty, "#2563eb", "TV", 24, 13, "RELEASING", null, null, "https://anilist.co/anime/176496"),
        new(171018, "DAN DA DAN", "DAN DA DAN", string.Empty, "#e11d48", "TV", 24, 12, "RELEASING", null, null, "https://anilist.co/anime/171018"),
    ];

    private const string SectionName = "anime";
    private const string GraphQlEndpoint = "https://graphql.anilist.co";
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan CoverNotifyDebounce = TimeSpan.FromMilliseconds(250);

    private const string BatchByIdQuery = """
        query ($ids: [Int], $page: Int) {
          Page(page: $page, perPage: 50) {
            media(id_in: $ids, type: ANIME) {
              id
              title { english romaji }
              coverImage { medium color }
              format
              duration
              episodes
              status
              siteUrl
              nextAiringEpisode { airingAt episode }
            }
          }
        }
        """;

    private const string CatalogQuery = """
        query ($status: MediaStatus, $perPage: Int) {
          Page(page: 1, perPage: $perPage) {
            media(type: ANIME, status: $status, sort: [POPULARITY_DESC], isAdult: false) {
              id
              title { english romaji }
              coverImage { medium color }
              format
              duration
              episodes
              status
              siteUrl
              nextAiringEpisode { airingAt episode }
            }
          }
        }
        """;

    private const string SearchQuery = """
        query ($search: String) {
          Page(page: 1, perPage: 12) {
            media(search: $search, type: ANIME, sort: [SEARCH_MATCH, POPULARITY_DESC], isAdult: false) {
              id
              title { english romaji }
              coverImage { medium color }
              format
              duration
              episodes
              status
              siteUrl
              nextAiringEpisode { airingAt episode }
            }
          }
        }
        """;

    private readonly HttpClient _http;
    private readonly Timer _timer;
    private readonly Timer _coverNotifyTimer;
    private readonly object _lock = new();
    private readonly ConcurrentDictionary<int, string> _coverPaths = new();
    private readonly ConcurrentDictionary<int, AiLogos.LogoBitmap?> _coverBitmaps = new();
    private readonly ConcurrentDictionary<int, byte> _coverTasks = new();
    private List<AnimeEntry> _followed = [];
    private IReadOnlyList<AnimeEntry>? _popularAiring;
    private IReadOnlyList<AnimeEntry>? _popularUpcoming;
    private DateTime? _checkedAt;
    private bool _lastFailed;
    private int _started;
    private int _isRefreshing;
    private int _disposed;

    public event Action? Changed;

    public AnimeService()
    {
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("DockPulse/1.0");
        _http.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        _timer = new Timer(_ => _ = RefreshAsync(), null, Timeout.Infinite, Timeout.Infinite);
        _coverNotifyTimer = new Timer(_ => RaiseChanged(), null, Timeout.Infinite, Timeout.Infinite);
        LoadFollowed();
    }

    public IReadOnlyList<AnimeEntry> Followed
    {
        get { lock (_lock) { return [.. _followed]; } }
    }

    public DateTime? CheckedAt
    {
        get { lock (_lock) { return _checkedAt; } }
    }

    public bool LastRefreshFailed
    {
        get { lock (_lock) { return _lastFailed; } }
    }

    public bool IsFollowing(int animeId)
    {
        lock (_lock)
        {
            return _followed.Any(a => a.Id == animeId);
        }
    }

    public void AddAnime(AnimeEntry entry)
    {
        lock (_lock)
        {
            int idx = _followed.FindIndex(a => a.Id == entry.Id);
            if (idx >= 0)
            {
                _followed[idx] = entry;
                return;
            }

            _followed.Add(entry);
        }

        SaveFollowed();
        StartCoverPipeline(entry.Id, entry.CoverUrl);
        RaiseChanged();
        _ = RefreshAsync();
    }

    public void RemoveAnime(int animeId)
    {
        lock (_lock)
        {
            _followed.RemoveAll(a => a.Id == animeId);
        }

        SaveFollowed();
        RaiseChanged();
    }

    public void EnsureStarted()
    {
        if (Interlocked.Exchange(ref _started, 1) == 1)
        {
            return;
        }

        _timer.Change(TimeSpan.Zero, RefreshInterval);
    }

    /// <summary>Upcoming episodes sorted by soonest air time.</summary>
    public IReadOnlyList<AnimeEntry> GetUpcoming()
    {
        var now = DateTime.Now;
        return Followed
            .Where(a => a.NextEpisode.HasValue && a.NextAirLocal.HasValue && a.NextAirLocal.Value > now.AddMinutes(-30))
            .OrderBy(a => a.NextAirLocal!.Value)
            .ToList();
    }

    /// <summary>The nearest upcoming episode for the Dock band.</summary>
    public AnimeEntry? GetDockAnime()
    {
        var upcoming = GetUpcoming();
        return upcoming.Count > 0 ? upcoming[0] : null;
    }

    public async Task RefreshAsync()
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
            var current = Followed;
            if (current.Count == 0)
            {
                lock (_lock)
                {
                    _checkedAt = DateTime.Now;
                    _lastFailed = false;
                }

                RaiseChanged();
                return;
            }

            var updatedById = new Dictionary<int, AnimeEntry>();
            bool failed = false;

            foreach (int[] chunk in current.Select(a => a.Id).Distinct().Chunk(50))
            {
                try
                {
                    var idsArray = new JsonArray();
                    foreach (int id in chunk)
                    {
                        idsArray.Add((JsonNode?)JsonValue.Create(id));
                    }

                    var vars = new JsonObject
                    {
                        ["ids"] = idsArray,
                        ["page"] = 1,
                    };

                    var fetched = await QueryMediaAsync(BatchByIdQuery, vars, CancellationToken.None).ConfigureAwait(false);
                    foreach (var entry in fetched)
                    {
                        updatedById[entry.Id] = entry;
                    }
                }
                catch
                {
                    failed = true;
                }
            }

            bool metadataChanged = false;
            List<AnimeEntry> latestFollowed;
            lock (_lock)
            {
                if (updatedById.Count > 0)
                {
                    for (int i = 0; i < _followed.Count; i++)
                    {
                        var existing = _followed[i];
                        if (updatedById.TryGetValue(existing.Id, out var fresh))
                        {
                            if (!string.Equals(existing.Title, fresh.Title, StringComparison.Ordinal) ||
                                !string.Equals(existing.CoverUrl, fresh.CoverUrl, StringComparison.Ordinal))
                            {
                                metadataChanged = true;
                            }

                            _followed[i] = fresh;
                        }
                    }
                }

                _checkedAt = DateTime.Now;
                _lastFailed = failed;
                latestFollowed = [.. _followed];
            }

            if (metadataChanged)
            {
                SaveFollowed();
            }

            foreach (var anime in latestFollowed)
            {
                StartCoverPipeline(anime.Id, anime.CoverUrl);
            }
        }
        finally
        {
            Interlocked.Exchange(ref _isRefreshing, 0);
        }

        RaiseChanged();
    }

    public async Task<(IReadOnlyList<AnimeEntry> Airing, IReadOnlyList<AnimeEntry> Upcoming)> GetCatalogAsync(CancellationToken ct = default)
    {
        EnsureStarted();
        if (_popularAiring is not null && _popularUpcoming is not null)
        {
            return (_popularAiring, _popularUpcoming);
        }

        var airingTask = QueryMediaAsync(
            CatalogQuery,
            new JsonObject { ["status"] = "RELEASING", ["perPage"] = 15 },
            ct);
        var upcomingTask = QueryMediaAsync(
            CatalogQuery,
            new JsonObject { ["status"] = "NOT_YET_RELEASED", ["perPage"] = 6 },
            ct);

        await Task.WhenAll(airingTask, upcomingTask).ConfigureAwait(false);
        _popularAiring = await airingTask.ConfigureAwait(false);
        _popularUpcoming = await upcomingTask.ConfigureAwait(false);
        return (_popularAiring, _popularUpcoming);
    }

    public async Task<IReadOnlyList<AnimeEntry>> SearchAsync(string query, CancellationToken ct = default)
    {
        EnsureStarted();
        if (string.IsNullOrWhiteSpace(query))
        {
            return [];
        }

        return await QueryMediaAsync(
            SearchQuery,
            new JsonObject { ["search"] = query.Trim() },
            ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Fast non-blocking lookup for a cached local cover thumbnail (.jpg or .png).
    /// Returns null while downloading in the background; Changed fires once ready.
    /// </summary>
    public string? GetCoverPath(int animeId, string coverUrl)
    {
        if (_coverPaths.TryGetValue(animeId, out var cachedPath))
        {
            return cachedPath;
        }

        if (TryFindExistingCoverFile(animeId) is { } existing)
        {
            _coverPaths[animeId] = existing;
            StartCoverPipeline(animeId, coverUrl);
            return existing;
        }

        StartCoverPipeline(animeId, coverUrl);
        return null;
    }

    /// <summary>
    /// Pure in-memory lookup for the decoded cover bitmap (never blocks or calls WIC on the caller thread).
    /// </summary>
    public AiLogos.LogoBitmap? GetCoverBitmap(int animeId, string coverUrl)
    {
        if (_coverBitmaps.TryGetValue(animeId, out var cached))
        {
            return cached;
        }

        StartCoverPipeline(animeId, coverUrl);
        return null;
    }

    private void StartCoverPipeline(int animeId, string coverUrl)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (_coverPaths.ContainsKey(animeId) && _coverBitmaps.ContainsKey(animeId))
        {
            return;
        }

        if (_coverTasks.TryAdd(animeId, 0))
        {
            _ = Task.Run(() => EnsureCoverReadyAsync(animeId, coverUrl));
        }
    }

    private async Task EnsureCoverReadyAsync(int animeId, string coverUrl)
    {
        bool updatedAnything = false;
        try
        {
            string? path = TryFindExistingCoverFile(animeId);
            byte[]? bytes = null;

            if (path is not null)
            {
                _coverPaths[animeId] = path;
                bytes = await File.ReadAllBytesAsync(path).ConfigureAwait(false);
            }
            else if (!string.IsNullOrWhiteSpace(coverUrl))
            {
                bytes = await _http.GetByteArrayAsync(coverUrl).ConfigureAwait(false);
                if (bytes.Length < 32)
                {
                    _coverTasks.TryRemove(animeId, out _);
                    return;
                }

                string dir = DockPulseHelpers.GetCacheDirectory("anime-covers");
                if (IsPng(bytes))
                {
                    path = Path.Combine(dir, $"{animeId.ToString(CultureInfo.InvariantCulture)}.png");
                    await File.WriteAllBytesAsync(path, bytes).ConfigureAwait(false);
                }
                else if (IsJpeg(bytes))
                {
                    path = Path.Combine(dir, $"{animeId.ToString(CultureInfo.InvariantCulture)}.jpg");
                    await File.WriteAllBytesAsync(path, bytes).ConfigureAwait(false);
                }
                else
                {
                    // Convert WebP or other formats to PNG so Windows Command Palette & Dock render it cleanly
                    var decodedOther = await DecodeImageWithWicAsync(bytes).ConfigureAwait(false);
                    if (decodedOther is { } bmpOther)
                    {
                        _coverBitmaps[animeId] = bmpOther;
                        path = Path.Combine(dir, $"{animeId.ToString(CultureInfo.InvariantCulture)}.png");
                        byte[] pngBytes = EncodeRgbaToPng(bmpOther.Rgba, bmpOther.Width, bmpOther.Height);
                        await File.WriteAllBytesAsync(path, pngBytes).ConfigureAwait(false);
                    }
                }

                if (path is not null)
                {
                    _coverPaths[animeId] = path;
                    updatedAnything = true;
                }
            }

            if (bytes is not null && !_coverBitmaps.ContainsKey(animeId))
            {
                AiLogos.LogoBitmap? decoded = null;
                if (AiLogos.TryDecodePng(bytes, out var pngRgba, out int pw, out int ph))
                {
                    decoded = new AiLogos.LogoBitmap(pngRgba, pw, ph);
                }
                else
                {
                    decoded = await DecodeImageWithWicAsync(bytes).ConfigureAwait(false);
                }

                if (decoded is not null)
                {
                    _coverBitmaps[animeId] = decoded;
                    updatedAnything = true;
                }
            }
        }
        catch
        {
            // Allow retry later on transient network/decode error
            _coverTasks.TryRemove(animeId, out _);
            return;
        }

        if (updatedAnything)
        {
            ScheduleDebouncedChanged();
        }
    }

    private void ScheduleDebouncedChanged()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        try
        {
            _coverNotifyTimer.Change(CoverNotifyDebounce, Timeout.InfiniteTimeSpan);
        }
        catch (ObjectDisposedException)
        {
            // Ignore shutdown race
        }
    }

    private static string? TryFindExistingCoverFile(int animeId)
    {
        string dir = DockPulseHelpers.GetCacheDirectory("anime-covers");
        string idText = animeId.ToString(CultureInfo.InvariantCulture);

        string jpg = Path.Combine(dir, idText + ".jpg");
        if (File.Exists(jpg))
        {
            return jpg;
        }

        string png = Path.Combine(dir, idText + ".png");
        if (File.Exists(png))
        {
            return png;
        }

        return null;
    }

    private static bool IsPng(byte[] bytes) =>
        bytes.Length >= 8 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47;

    private static bool IsJpeg(byte[] bytes) =>
        bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF;

    private static byte[] EncodeRgbaToPng(byte[] rgba, int width, int height)
    {
        var canvas = new GdiCanvas(width, height, scale: 1);
        canvas.FillCard(0, 0, 0, 0);
        canvas.DrawImageRoundedCover(rgba, width, height, 0, 0, width, height, 0);
        return canvas.EncodePng();
    }

    private static async Task<AiLogos.LogoBitmap?> DecodeImageWithWicAsync(byte[] bytes)
    {
        using var stream = new InMemoryRandomAccessStream();
        using (var writer = new DataWriter(stream.GetOutputStreamAt(0)))
        {
            writer.WriteBytes(bytes);
            await writer.StoreAsync();
            await writer.FlushAsync();
            writer.DetachStream();
        }

        stream.Seek(0);
        var decoder = await BitmapDecoder.CreateAsync(stream);
        var provider = await decoder.GetPixelDataAsync(
            BitmapPixelFormat.Rgba8,
            BitmapAlphaMode.Straight,
            new BitmapTransform(),
            ExifOrientationMode.RespectExifOrientation,
            ColorManagementMode.DoNotColorManage);
        byte[] rgba = provider.DetachPixelData();
        return new AiLogos.LogoBitmap(rgba, (int)decoder.OrientedPixelWidth, (int)decoder.OrientedPixelHeight);
    }

    private async Task<IReadOnlyList<AnimeEntry>> QueryMediaAsync(string query, JsonObject variables, CancellationToken ct)
    {
        var payload = new JsonObject
        {
            ["query"] = query,
            ["variables"] = variables,
        };

        using var content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json");
        using var response = await _http.PostAsync(GraphQlEndpoint, content, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        string json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

        using var doc = JsonDocument.Parse(json);
        var list = new List<AnimeEntry>();
        if (!doc.RootElement.TryGetProperty("data", out var data) ||
            !data.TryGetProperty("Page", out var page) ||
            !page.TryGetProperty("media", out var media) ||
            media.ValueKind != JsonValueKind.Array)
        {
            return list;
        }

        foreach (var item in media.EnumerateArray())
        {
            if (ParseMedia(item) is { } parsed)
            {
                list.Add(parsed);
            }
        }

        return list;
    }

    private static AnimeEntry? ParseMedia(JsonElement m)
    {
        if (!m.TryGetProperty("id", out var idEl) || idEl.ValueKind != JsonValueKind.Number)
        {
            return null;
        }

        int id = idEl.GetInt32();
        string title = string.Empty;
        if (m.TryGetProperty("title", out var titleEl) && titleEl.ValueKind == JsonValueKind.Object)
        {
            if (!DockPulseHelpers.TryReadString(titleEl, "english", out title) || string.IsNullOrWhiteSpace(title))
            {
                DockPulseHelpers.TryReadString(titleEl, "romaji", out title);
            }
        }

        if (string.IsNullOrWhiteSpace(title))
        {
            return null;
        }

        string coverUrl = string.Empty;
        string accentColor = string.Empty;
        if (m.TryGetProperty("coverImage", out var coverEl) && coverEl.ValueKind == JsonValueKind.Object)
        {
            DockPulseHelpers.TryReadString(coverEl, "medium", out coverUrl);
            DockPulseHelpers.TryReadString(coverEl, "color", out accentColor);
        }

        DockPulseHelpers.TryReadString(m, "format", out var format);
        DockPulseHelpers.TryReadString(m, "status", out var status);
        DockPulseHelpers.TryReadString(m, "siteUrl", out var siteUrl);

        int duration = m.TryGetProperty("duration", out var durEl) && durEl.ValueKind == JsonValueKind.Number
            ? durEl.GetInt32()
            : 24;
        int? totalEpisodes = m.TryGetProperty("episodes", out var epsEl) && epsEl.ValueKind == JsonValueKind.Number
            ? epsEl.GetInt32()
            : null;

        int? nextEp = null;
        DateTime? nextAirLocal = null;
        if (m.TryGetProperty("nextAiringEpisode", out var nextEl) && nextEl.ValueKind == JsonValueKind.Object)
        {
            if (nextEl.TryGetProperty("episode", out var epNum) && epNum.ValueKind == JsonValueKind.Number)
            {
                nextEp = epNum.GetInt32();
            }

            if (nextEl.TryGetProperty("airingAt", out var airAt) && airAt.ValueKind == JsonValueKind.Number)
            {
                nextAirLocal = DateTimeOffset.FromUnixTimeSeconds(airAt.GetInt64()).LocalDateTime;
            }
        }

        return new AnimeEntry(
            Id: id,
            Title: title.Trim(),
            ShortTitle: BuildShortTitle(title.Trim()),
            CoverUrl: coverUrl ?? string.Empty,
            AccentColor: string.IsNullOrWhiteSpace(accentColor) ? "#38bdf8" : accentColor.Trim(),
            Format: FormatMediaType(format),
            DurationMinutes: duration > 0 ? duration : 24,
            TotalEpisodes: totalEpisodes,
            Status: status ?? string.Empty,
            NextEpisode: nextEp,
            NextAirLocal: nextAirLocal,
            SiteUrl: string.IsNullOrWhiteSpace(siteUrl) ? $"https://anilist.co/anime/{id}" : siteUrl);
    }

    private static string FormatMediaType(string? raw) => (raw ?? string.Empty).ToUpperInvariant() switch
    {
        "TV" => "TV",
        "TV_SHORT" => "TV Short",
        "ONA" => "ONA",
        "OVA" => "OVA",
        "MOVIE" => "Movie",
        "SPECIAL" => "Special",
        _ => "Anime",
    };

    private static string BuildShortTitle(string title)
    {
        string shortened = title
            .Replace(" Season ", " S", StringComparison.OrdinalIgnoreCase)
            .Replace(" Part ", " P", StringComparison.OrdinalIgnoreCase);
        return shortened.Length <= 22 ? shortened : $"{shortened[..21].TrimEnd()}…";
    }

    private void LoadFollowed()
    {
        JsonObject? section = SettingsStore.GetSection(SectionName);
        if (section is null || section["list"] is not JsonArray array)
        {
            return;
        }

        var loaded = new List<AnimeEntry>();
        foreach (JsonNode? node in array)
        {
            if (node is not JsonObject obj || !SettingsStore.TryGetInt(obj, "id", out int id) || id <= 0)
            {
                continue;
            }

            if (loaded.Any(a => a.Id == id))
            {
                continue;
            }

            SettingsStore.TryGetString(obj, "title", out string title);
            if (string.IsNullOrWhiteSpace(title))
            {
                continue;
            }

            SettingsStore.TryGetString(obj, "shortTitle", out string shortTitle);
            SettingsStore.TryGetString(obj, "coverUrl", out string coverUrl);
            SettingsStore.TryGetString(obj, "accentColor", out string accentColor);
            SettingsStore.TryGetString(obj, "format", out string format);
            SettingsStore.TryGetString(obj, "siteUrl", out string siteUrl);

            loaded.Add(new AnimeEntry(
                Id: id,
                Title: title,
                ShortTitle: string.IsNullOrWhiteSpace(shortTitle) ? BuildShortTitle(title) : shortTitle,
                CoverUrl: coverUrl ?? string.Empty,
                AccentColor: string.IsNullOrWhiteSpace(accentColor) ? "#38bdf8" : accentColor,
                Format: string.IsNullOrWhiteSpace(format) ? "TV" : format,
                DurationMinutes: 24,
                TotalEpisodes: null,
                Status: string.Empty,
                NextEpisode: null,
                NextAirLocal: null,
                SiteUrl: string.IsNullOrWhiteSpace(siteUrl) ? $"https://anilist.co/anime/{id}" : siteUrl));
        }

        _followed = loaded;
    }

    private void SaveFollowed()
    {
        var current = Followed;
        var array = new JsonArray();
        foreach (var a in current)
        {
            array.Add((JsonNode)new JsonObject
            {
                ["id"] = a.Id,
                ["title"] = a.Title,
                ["shortTitle"] = a.ShortTitle,
                ["coverUrl"] = a.CoverUrl,
                ["accentColor"] = a.AccentColor,
                ["format"] = a.Format,
                ["siteUrl"] = a.SiteUrl,
            });
        }

        SettingsStore.SetSection(SectionName, new JsonObject { ["list"] = array });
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

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        _timer.Dispose();
        _coverNotifyTimer.Dispose();
        _http.Dispose();
    }
}
