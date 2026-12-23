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

internal sealed partial class AnimePage : ListPage, IDisposable
{
    private readonly AnimeService _service;
    private readonly AnimeAddPage _addPage;
    private readonly bool _inDock;

    /// <param name="inDock">True for the page the Dock band opens, false for the one in the Command Palette window.</param>
    public AnimePage(AnimeService service, AnimeAddPage addPage, bool inDock)
    {
        _service = service;
        _addPage = addPage;
        _inDock = inDock;
        Id = inDock ? "com.dockpulse.page.anime.dock" : "com.dockpulse.page.anime";
        Name = "Anime";
        Title = "Anime";
        Icon = new IconInfo("\uE8B2");
        PlaceholderText = "Filter anime and episodes...";
        ShowDetails = true;
        _service.Changed += OnChanged;
    }

    public override IListItem[] GetItems()
    {
        _service.EnsureStarted();
        var followed = _service.Followed;
        var items = new List<IListItem>();

        if (followed.Count == 0)
        {
            items.Add(new ListItem(_addPage)
            {
                Title = "Add your anime",
                Subtitle = "Search AniList to track upcoming episode countdowns and air dates",
                Icon = new IconInfo("\uE710"),
            });

            foreach (var pick in AnimeService.QuickPicks)
            {
                var entry = pick;
                items.Add(new ListItem(new ActionCommand(
                    "Add Anime",
                    () =>
                    {
                        _service.AddAnime(entry);
                        DockPulseHelpers.ShowInlineToast($"Added {entry.Title}");
                    },
                    new IconInfo("\uE710")))
                {
                    Title = $"Follow {entry.Title}",
                    Subtitle = "Popular airing • Track next episode countdown",
                    Icon = new IconInfo("\uE8B2"),
                });
            }

            items.Add(SourceItem());
            return [.. items];
        }

        var now = DateTime.Now;
        var upcoming = _service.GetUpcoming();

        foreach (var anime in upcoming)
        {
            items.Add(UpcomingItem(anime, now));
        }

        if (upcoming.Count == 0)
        {
            items.Add(new ListItem(new ActionCommand("Refresh Now", () => _ = _service.RefreshAsync(), new IconInfo("\uE72C")))
            {
                Section = "Airing soon",
                Title = _service.CheckedAt is null
                    ? "Loading episode schedule..."
                    : _service.LastRefreshFailed
                        ? "Couldn't reach AniList"
                        : "No upcoming episodes scheduled",
                Subtitle = _service.LastRefreshFailed
                    ? "Check your internet connection, then refresh"
                    : "Upcoming episodes for your followed anime show here",
                Icon = new IconInfo(_service.LastRefreshFailed ? "\uE7BA" : "\uE8B2"),
            });
        }

        foreach (var anime in followed)
        {
            int animeId = anime.Id;
            string animeTitle = anime.Title;
            string when = anime.NextAirLocal is { } air ? FootballPage.FormatWhen(air) : string.Empty;
            string cd = anime.NextAirLocal is { } airDt ? FootballPage.FormatCountdown(airDt, now) : string.Empty;
            string sub = anime.NextEpisode is { } ep && !string.IsNullOrEmpty(when)
                ? (string.IsNullOrEmpty(cd)
                    ? string.Create(CultureInfo.InvariantCulture, $"Next: Ep {ep}  •  {when}")
                    : string.Create(CultureInfo.InvariantCulture, $"Next: Ep {ep}  •  {when} ({cd})"))
                : string.Equals(anime.Status, "FINISHED", StringComparison.OrdinalIgnoreCase)
                    ? (anime.TotalEpisodes is { } tot
                        ? string.Create(CultureInfo.InvariantCulture, $"Finished  •  {tot} episodes")
                        : "Finished airing")
                    : "Not yet aired  •  Release date TBA";

            ITag tag = anime.NextEpisode is { } nextNum
                ? new Tag(string.Create(CultureInfo.InvariantCulture, $"Ep {nextNum}"))
                : new Tag(string.Equals(anime.Status, "FINISHED", StringComparison.OrdinalIgnoreCase) ? "Done" : "TBA");

            items.Add(new ListItem(new OpenUriCommand("Open on AniList", anime.SiteUrl, new IconInfo("\uE774")))
            {
                Section = "My anime",
                Title = anime.Title,
                Subtitle = sub,
                Icon = CoverIcon(_service, anime),
                Tags = [tag],
                Details = BuildDetails(anime, now),
                MoreCommands =
                [
                    new CommandContextItem(new ActionCommand(
                        "Remove Anime",
                        () =>
                        {
                            _service.RemoveAnime(animeId);
                            DockPulseHelpers.ShowInlineToast($"Removed {animeTitle}");
                        },
                        new IconInfo("\uE74D"))),
                ],
            });
        }

        items.Add(new ListItem(_addPage)
        {
            Section = "My anime",
            Title = "Add Anime...",
            Subtitle = "Search AniList for airing and upcoming anime",
            Icon = new IconInfo("\uE710"),
        });

        items.Add(new ListItem(new ActionCommand("Refresh Now", () => _ = _service.RefreshAsync(), new IconInfo("\uE72C")))
        {
            Section = "About",
            Title = "Refresh Schedule",
            Subtitle = _service.CheckedAt is { } at
                ? $"Last checked at {at.ToString("HH:mm", CultureInfo.InvariantCulture)}"
                : "Checking...",
            Icon = new IconInfo("\uE72C"),
        });

        items.Add(SourceItem());
        DockPulseHelpers.KeepDetailsOpen(items);
        return [.. items];
    }

    private ListItem UpcomingItem(AnimeEntry anime, DateTime now)
    {
        var air = anime.NextAirLocal!.Value;
        string when = FootballPage.FormatWhen(air);
        string cd = FootballPage.FormatCountdown(air, now);
        ITag[] tags = string.IsNullOrEmpty(cd)
            ? [new Tag(when)]
            : [new Tag(when), DockPulseHelpers.CreateTag(cd, TagTone.Accent)];

        string epPart = anime.TotalEpisodes is { } tot
            ? string.Create(CultureInfo.InvariantCulture, $" • {tot} eps")
            : string.Empty;
        string sub = string.Create(CultureInfo.InvariantCulture, $"{anime.Format} • {anime.DurationMinutes}m{epPart}");

        int animeId = anime.Id;
        string animeTitle = anime.Title;

        return new ListItem(new OpenUriCommand("Open on AniList", anime.SiteUrl, new IconInfo("\uE774")))
        {
            Section = "Airing soon",
            Title = string.Create(CultureInfo.InvariantCulture, $"{anime.ShortTitle} — Ep {anime.NextEpisode}"),
            Subtitle = sub,
            Icon = CoverIcon(_service, anime),
            Tags = tags,
            Details = BuildDetails(anime, now),
            MoreCommands =
            [
                new CommandContextItem(new ActionCommand("Refresh Schedule", () => _ = _service.RefreshAsync(), new IconInfo("\uE72C"))),
                new CommandContextItem(new ActionCommand(
                    "Remove Anime",
                    () =>
                    {
                        _service.RemoveAnime(animeId);
                        DockPulseHelpers.ShowInlineToast($"Removed {animeTitle}");
                    },
                    new IconInfo("\uE74D"))),
            ],
        };
    }

    private Details BuildDetails(AnimeEntry anime, DateTime now)
    {
        string meta;
        if (anime.NextEpisode is { } ep && anime.NextAirLocal is { } air)
        {
            string epProgress = anime.TotalEpisodes is { } tot
                ? string.Create(CultureInfo.InvariantCulture, $"Episode {ep} of {tot}")
                : string.Create(CultureInfo.InvariantCulture, $"Episode {ep} (Ongoing)");
            string cd = FootballPage.FormatCountdown(air, now);
            meta =
                $"**Next Episode:** {epProgress}  \n" +
                $"**Starts in:** {(string.IsNullOrEmpty(cd) ? "Starting soon" : cd)}  \n" +
                $"**Airs:** {CalendarService.LongDate(air)}, {air.ToString("HH:mm", CultureInfo.InvariantCulture)} (your time)";
        }
        else if (string.Equals(anime.Status, "FINISHED", StringComparison.OrdinalIgnoreCase))
        {
            meta = anime.TotalEpisodes is { } tot
                ? string.Create(CultureInfo.InvariantCulture, $"**Status:** Finished ({tot} episodes)")
                : "**Status:** Finished airing";
        }
        else
        {
            meta = "**Status:** Release date TBA";
        }

        return DockPulseHelpers.CreateDetails(anime.Title, $"{CardMarkdown(anime)}\n\n{meta}", _inDock);
    }

    private string CardMarkdown(AnimeEntry anime)
    {
        var cover = _service.GetCoverBitmap(anime.Id, anime.CoverUrl);
        string airKey = anime.NextAirLocal is { } air
            ? $"{air:yyyyMMddHHmm}"
            : string.Empty;
        string version = $"{anime.NextEpisode}|{anime.TotalEpisodes}|{anime.Status}|{airKey}|{DateTime.Today:yyyyMMdd}|{cover is not null}";
        return CardImageStore.Shared.Markdown(
            anime.Title,
            string.Create(CultureInfo.InvariantCulture, $"anime-{anime.Id}"),
            () => AnimeCardRenderer.RenderEpisodePng(anime, cover),
            version);
    }

    internal static IconInfo CoverIcon(AnimeService service, AnimeEntry anime) =>
        service.GetCoverPath(anime.Id, anime.CoverUrl) is { } path
            ? new IconInfo(path)
            : new IconInfo("\uE8B2");

    private static ListItem SourceItem() =>
        new(new OpenUriCommand("Open " + AnimeService.SourceName, AnimeService.SourceUrl, new IconInfo("\uE774")))
        {
            Section = "About",
            Title = "Schedule from " + AnimeService.SourceName,
            Subtitle = "Checked every 30 minutes • exact episode air times in your local timezone",
            Icon = new IconInfo("\uE72E"),
        };

    private void OnChanged() => RaiseItemsChanged();

    public void Dispose() => _service.Changed -= OnChanged;
}
