using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using DockPulse.Commands;
using DockPulse.Helpers;
using DockPulse.Services;
using Microsoft.CommandPalette.Extensions;
using Microsoft.CommandPalette.Extensions.Toolkit;

namespace DockPulse.Pages;

/// <summary>Browse popular airing/upcoming anime or search AniList live to add/remove shows.</summary>
internal sealed partial class AnimeAddPage : DynamicListPage, IDisposable
{
    private readonly AnimeService _service;
    private readonly object _lock = new();
    private IReadOnlyList<AnimeEntry>? _airing;
    private IReadOnlyList<AnimeEntry>? _upcoming;
    private bool _catalogFailed;
    private int _catalogLoading;

    private CancellationTokenSource? _searchCts;
    private string _activeQuery = string.Empty;
    private IReadOnlyList<AnimeEntry>? _searchResults;
    private bool _searchFailed;
    private bool _searching;

    public AnimeAddPage(AnimeService service)
    {
        _service = service;
        Id = "com.dockpulse.page.anime.add";
        Name = "Add Anime";
        Title = "Add Anime";
        Icon = new IconInfo("\uE710");
        PlaceholderText = "Search anime on AniList...";
        _service.Changed += OnChanged;
    }

    public override void UpdateSearchText(string oldSearch, string newSearch)
    {
        string prevTrimmed = (oldSearch ?? string.Empty).Trim();
        string trimmed = (newSearch ?? string.Empty).Trim();
        if (string.Equals(prevTrimmed, trimmed, StringComparison.Ordinal))
        {
            return;
        }

        CancellationTokenSource? previous;
        CancellationTokenSource? nextCts = null;
        bool hadActiveQuery;

        lock (_lock)
        {
            hadActiveQuery = !string.IsNullOrEmpty(_activeQuery);
            previous = _searchCts;
            _activeQuery = trimmed;
            _searchFailed = false;

            if (string.IsNullOrEmpty(trimmed))
            {
                _searchCts = null;
                _searchResults = null;
                _searching = false;
            }
            else
            {
                nextCts = new CancellationTokenSource();
                _searchCts = nextCts;
                _searching = true;
            }
        }

        try
        {
            previous?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already disposed
        }

        if (nextCts is not null)
        {
            IsLoading = true;
            _ = RunDebouncedSearchAsync(trimmed, nextCts);
            RaiseItemsChanged();
        }
        else if (hadActiveQuery)
        {
            IsLoading = false;
            RaiseItemsChanged();
        }
    }

    public override IListItem[] GetItems()
    {
        string query;
        IReadOnlyList<AnimeEntry>? searchResults;
        bool searching;
        bool searchFailed;
        IReadOnlyList<AnimeEntry>? airing;
        IReadOnlyList<AnimeEntry>? upcoming;
        bool catalogFailed;

        lock (_lock)
        {
            query = _activeQuery;
            searchResults = _searchResults;
            searching = _searching;
            searchFailed = _searchFailed;
            airing = _airing;
            upcoming = _upcoming;
            catalogFailed = _catalogFailed;
        }

        var now = DateTime.Now;
        var items = new List<IListItem>();

        if (!string.IsNullOrEmpty(query))
        {
            if (searching && (searchResults is null || searchResults.Count == 0))
            {
                items.Add(new ListItem(new NoOpCommand())
                {
                    Section = "Search results",
                    Title = $"Searching AniList for \"{query}\"...",
                    Subtitle = "Live results from AniList",
                    Icon = new IconInfo("\uE895"),
                });
                return [.. items];
            }

            if (searchFailed)
            {
                items.Add(new ListItem(new ActionCommand("Try Again", () => UpdateSearchText(string.Empty, query), new IconInfo("\uE72C")))
                {
                    Section = "Search results",
                    Title = "Couldn't search AniList",
                    Subtitle = "Check your internet connection, then try again",
                    Icon = new IconInfo("\uE7BA"),
                });
                return [.. items];
            }

            if (searchResults is null || searchResults.Count == 0)
            {
                items.Add(new ListItem(new NoOpCommand())
                {
                    Section = "Search results",
                    Title = $"No anime found for \"{query}\"",
                    Subtitle = "Try another English or Romaji title",
                    Icon = new IconInfo("\uE721"),
                });
                return [.. items];
            }

            foreach (var entry in searchResults)
            {
                items.Add(AnimeItem(entry, "Search results", now));
            }

            return [.. items];
        }

        StartCatalogLoad();
        if (airing is null && upcoming is null)
        {
            items.Add(new ListItem(new ActionCommand("Try Again", RetryCatalog, new IconInfo("\uE72C")))
            {
                Section = "Popular airing",
                Title = catalogFailed ? "Couldn't load AniList catalog" : "Loading popular airing anime...",
                Subtitle = catalogFailed ? "Check your internet connection, then try again" : "Type above to search any anime on AniList",
                Icon = new IconInfo(catalogFailed ? "\uE7BA" : "\uE895"),
            });
            return [.. items];
        }

        if (airing is not null)
        {
            foreach (var entry in airing)
            {
                items.Add(AnimeItem(entry, "Popular airing", now));
            }
        }

        if (upcoming is not null)
        {
            foreach (var entry in upcoming)
            {
                items.Add(AnimeItem(entry, "Upcoming", now));
            }
        }

        return [.. items];
    }

    private ListItem AnimeItem(AnimeEntry entry, string section, DateTime now)
    {
        bool added = _service.IsFollowing(entry.Id);
        string sub;
        if (entry.NextEpisode is { } ep && entry.NextAirLocal is { } air)
        {
            string when = FootballPage.FormatWhen(air);
            string cd = FootballPage.FormatCountdown(air, now);
            sub = string.IsNullOrEmpty(cd)
                ? string.Create(CultureInfo.InvariantCulture, $"Ep {ep}  •  {when}")
                : string.Create(CultureInfo.InvariantCulture, $"Ep {ep}  •  {when} ({cd})");
        }
        else if (string.Equals(entry.Status, "FINISHED", StringComparison.OrdinalIgnoreCase))
        {
            sub = entry.TotalEpisodes is { } tot
                ? string.Create(CultureInfo.InvariantCulture, $"Finished  •  {tot} episodes")
                : "Finished airing";
        }
        else
        {
            sub = $"{entry.Format}  •  Upcoming (Date TBA)";
        }

        ITag[] tags = added
            ? [DockPulseHelpers.CreateTag("Added", TagTone.Accent)]
            : entry.NextEpisode is { } nextNum
                ? [new Tag(string.Create(CultureInfo.InvariantCulture, $"Ep {nextNum}"))]
                : [new Tag(string.Equals(entry.Status, "FINISHED", StringComparison.OrdinalIgnoreCase) ? "Finished" : "Upcoming")];

        var icon = !string.IsNullOrWhiteSpace(entry.CoverUrl)
            ? new IconInfo(entry.CoverUrl)
            : new IconInfo("\uE8B2");

        return new ListItem(new ActionCommand(
            added ? "Remove Anime" : "Add Anime",
            () =>
            {
                if (_service.IsFollowing(entry.Id))
                {
                    _service.RemoveAnime(entry.Id);
                    DockPulseHelpers.ShowInlineToast($"Removed {entry.Title}");
                }
                else
                {
                    _service.AddAnime(entry);
                    DockPulseHelpers.ShowInlineToast($"Added {entry.Title}");
                }
            },
            new IconInfo(added ? "\uE74D" : "\uE710")))
        {
            Section = section,
            Title = entry.Title,
            Subtitle = sub,
            Icon = icon,
            Tags = tags,
        };
    }

    private async Task RunDebouncedSearchAsync(string query, CancellationTokenSource cts)
    {
        var ct = cts.Token;
        try
        {
            await Task.Delay(350, ct).ConfigureAwait(false);
            var results = await _service.SearchAsync(query, ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested)
            {
                return;
            }

            lock (_lock)
            {
                if (!string.Equals(_activeQuery, query, StringComparison.Ordinal))
                {
                    return;
                }

                _searchResults = results;
                _searching = false;
                _searchFailed = false;
            }

            IsLoading = false;
            RaiseItemsChanged();
        }
        catch (OperationCanceledException)
        {
            // Superseded by newer keystroke
        }
        catch
        {
            lock (_lock)
            {
                if (!string.Equals(_activeQuery, query, StringComparison.Ordinal))
                {
                    return;
                }

                _searching = false;
                _searchFailed = true;
            }

            IsLoading = false;
            RaiseItemsChanged();
        }
        finally
        {
            cts.Dispose();
        }
    }

    private void RetryCatalog()
    {
        lock (_lock)
        {
            _catalogFailed = false;
        }

        Interlocked.Exchange(ref _catalogLoading, 0);
        StartCatalogLoad();
    }

    private void StartCatalogLoad()
    {
        if (Interlocked.Exchange(ref _catalogLoading, 1) == 1)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            IsLoading = true;
            try
            {
                var (airing, upcoming) = await _service.GetCatalogAsync().ConfigureAwait(false);
                lock (_lock)
                {
                    _airing = airing;
                    _upcoming = upcoming;
                    _catalogFailed = false;
                }
            }
            catch
            {
                lock (_lock)
                {
                    _catalogFailed = true;
                }
            }
            finally
            {
                IsLoading = false;
            }

            RaiseItemsChanged();
        });
    }

    private void OnChanged()
    {
        // Only notify when this page has been opened (loaded catalog or active query)
        if (Volatile.Read(ref _catalogLoading) != 0 || !string.IsNullOrEmpty(_activeQuery))
        {
            RaiseItemsChanged();
        }
    }

    public void Dispose()
    {
        _service.Changed -= OnChanged;
        lock (_lock)
        {
            try
            {
                _searchCts?.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Already disposed by task
            }

            _searchCts = null;
        }
    }
}
