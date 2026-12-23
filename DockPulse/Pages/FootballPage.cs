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

internal sealed partial class FootballPage : ListPage, IDisposable
{
    private readonly FootballService _service;
    private readonly FootballAddTeamPage _addPage;
    private readonly bool _inDock;

    /// <param name="inDock">True for the page the Dock band opens, false for the one in the Command Palette window.</param>
    public FootballPage(FootballService service, FootballAddTeamPage addPage, bool inDock)
    {
        _service = service;
        _addPage = addPage;
        _inDock = inDock;
        Id = inDock ? "com.dockpulse.page.football.dock" : "com.dockpulse.page.football";
        Name = "Football";
        Title = "Football";
        Icon = new IconInfo("\uE734");
        PlaceholderText = "Filter matches and teams...";
        ShowDetails = true;
        _service.Changed += OnChanged;
    }

    public override IListItem[] GetItems()
    {
        _service.EnsureStarted();
        var teams = _service.Teams;
        var items = new List<IListItem>();

        if (teams.Count == 0)
        {
            items.Add(new ListItem(_addPage)
            {
                Title = "Add your teams",
                Subtitle = "Pick clubs from Champions League, European leagues, MLS and the Saudi Pro League",
                Icon = new IconInfo("\uE710"),
            });
            foreach (var star in FootballService.Stars)
            {
                var team = star.Team;
                items.Add(new ListItem(new ActionCommand(
                    "Add Team",
                    () =>
                    {
                        _service.AddTeam(team);
                        DockPulseHelpers.ShowInlineToast($"Added {team.Name}");
                    },
                    new IconInfo("\uE710")))
                {
                    Title = $"Follow {star.Player}",
                    Subtitle = $"Adds {team.Name} ({FootballService.LeagueName(team.League)})",
                    Icon = CrestIcon(_service, team.Id),
                });
            }

            items.Add(SourceItem());
            return [.. items];
        }

        var matches = _service.Matches;
        var now = DateTime.Now;
        foreach (var m in matches.Where(m => m.State == FootballMatchState.Live))
        {
            items.Add(MatchItem(m, "Live"));
        }

        foreach (var m in matches.Where(m => m.State == FootballMatchState.Scheduled && m.Kickoff > now.AddHours(-3)).OrderBy(m => m.Kickoff))
        {
            items.Add(MatchItem(m, "Coming up"));
        }

        foreach (var m in matches.Where(m => m.State == FootballMatchState.Final).OrderByDescending(m => m.Kickoff).Take(3))
        {
            items.Add(MatchItem(m, "Results"));
        }

        if (matches.Count == 0)
        {
            items.Add(new ListItem(new ActionCommand("Refresh Now", () => _ = _service.RefreshAsync(), new IconInfo("\uE72C")))
            {
                Section = "Matches",
                Title = _service.CheckedAt is null ? "Loading matches..." : _service.LastRefreshFailed ? "Couldn't reach ESPN" : "No matches in the next 3 weeks",
                Subtitle = _service.LastRefreshFailed ? "Check your internet connection, then refresh" : "Your teams' fixtures and results show here",
                Icon = new IconInfo(_service.LastRefreshFailed ? "\uE7BA" : "\uE734"),
            });
        }

        foreach (var team in teams)
        {
            var next = matches.Where(m => m.State == FootballMatchState.Scheduled && (m.Home.Id == team.Id || m.Away.Id == team.Id))
                              .OrderBy(m => m.Kickoff).FirstOrDefault();
            string league = FootballService.LeagueName(team.League);
            var teamId = team.Id;
            var teamName = team.Name;
            items.Add(new ListItem(new OpenUriCommand("Open Team on ESPN", $"https://www.espn.com/soccer/team/_/id/{Uri.EscapeDataString(team.Id)}", new IconInfo("\uE774")))
            {
                Section = "My teams",
                Title = team.Name,
                Subtitle = next is null ? league : $"{league}  •  next: {When(next)} vs {(next.Home.Id == team.Id ? next.Away : next.Home).ShortName}",
                Icon = CrestIcon(_service, team.Id),
                Details = next is null ? null : BuildDetails(next),
                MoreCommands =
                [
                    new CommandContextItem(new ActionCommand(
                        "Remove Team",
                        () =>
                        {
                            _service.RemoveTeam(teamId);
                            DockPulseHelpers.ShowInlineToast($"Removed {teamName}");
                        },
                        new IconInfo("\uE74D"))),
                ],
            });
        }

        items.Add(new ListItem(_addPage)
        {
            Section = "My teams",
            Title = "Add Team...",
            Subtitle = "Champions League, European leagues, MLS and Saudi Pro League",
            Icon = new IconInfo("\uE710"),
        });

        items.Add(new ListItem(new ActionCommand("Refresh Now", () => _ = _service.RefreshAsync(), new IconInfo("\uE72C")))
        {
            Section = "About",
            Title = "Refresh Scores",
            Subtitle = _service.CheckedAt is { } at ? $"Last checked at {at.ToString("HH:mm", CultureInfo.InvariantCulture)}" : "Checking...",
            Icon = new IconInfo("\uE72C"),
        });
        items.Add(SourceItem());
        DockPulseHelpers.KeepDetailsOpen(items);
        return [.. items];
    }

    private ListItem MatchItem(FootballMatch m, string section)
    {
        string league = FootballService.LeagueName(m.League);
        string subtitle = m.State switch
        {
            FootballMatchState.Scheduled => league,
            FootballMatchState.Live => $"{league}  •  Kicked off {m.Kickoff.ToString("HH:mm", CultureInfo.InvariantCulture)}",
            _ => $"{league}  •  {When(m)}",
        };

        return new ListItem(new OpenUriCommand("Open Match on ESPN", $"https://www.espn.com/soccer/match/_/gameId/{Uri.EscapeDataString(m.Id)}", new IconInfo("\uE774")))
        {
            Section = section,
            Title = MatchTitle(m),
            Subtitle = subtitle,
            Icon = CrestIcon(_service, _service.MyTeamIn(m).Id),
            Tags = MatchTags(m),
            Details = BuildDetails(m),
            MoreCommands =
            [
                new CommandContextItem(new ActionCommand("Refresh Scores", () => _ = _service.RefreshAsync(), new IconInfo("\uE72C"))),
            ],
        };
    }

    private Details BuildDetails(FootballMatch m)
    {
        string countdown = m.State == FootballMatchState.Scheduled
            ? FormatCountdown(m.Kickoff, DateTime.Now)
            : string.Empty;

        string extra = m.State switch
        {
            FootballMatchState.Live => $"**Live:** {FootballCardRenderer.ShortStatus(m.StatusDetail)}  \n",
            FootballMatchState.Final => "**Full time**  \n",
            _ => string.IsNullOrEmpty(countdown) ? string.Empty : $"**Starts in:** {countdown}  \n",
        };

        return DockPulseHelpers.CreateDetails(
            FootballService.LeagueName(m.League),
            $"{CardMarkdown(m)}\n\n{extra}" +
            $"**Kickoff:** {CalendarService.LongDate(m.Kickoff)}, {m.Kickoff.ToString("HH:mm", CultureInfo.InvariantCulture)} (your time)",
            _inDock);
    }

    private string CardMarkdown(FootballMatch m)
    {
        var home = _service.GetCrestBitmap(m.Home.Id);
        var away = _service.GetCrestBitmap(m.Away.Id);
        string version = $"{m.State}|{m.HomeScore}|{m.AwayScore}|{m.StatusDetail}|{m.Kickoff:HHmm}|{home is not null}|{away is not null}";
        return CardImageStore.Shared.Markdown(
            "Match",
            $"match-{m.Id}",
            () => FootballCardRenderer.RenderMatchPng(m, home, away),
            version);
    }

    internal static string MatchTitle(FootballMatch m) => m.State == FootballMatchState.Scheduled
        ? $"{m.Home.ShortName} vs {m.Away.ShortName}"
        : $"{m.Home.ShortName} {m.HomeScore}–{m.AwayScore} {m.Away.ShortName}";

    internal static ITag[] MatchTags(FootballMatch m)
    {
        if (m.State == FootballMatchState.Live)
        {
            return [DockPulseHelpers.CreateTag($"LIVE {FootballCardRenderer.ShortStatus(m.StatusDetail)}", TagTone.Ok)];
        }

        if (m.State == FootballMatchState.Final)
        {
            return [new Tag("FT")];
        }

        string countdown = FormatCountdown(m.Kickoff, DateTime.Now);
        return string.IsNullOrEmpty(countdown)
            ? [new Tag(When(m))]
            : [new Tag(When(m)), DockPulseHelpers.CreateTag(countdown, TagTone.Accent)];
    }

    /// <summary>Compact countdown like "2d", "4h 55m", or "45m" (empty once started).</summary>
    internal static string FormatCountdown(DateTime target, DateTime now)
    {
        int totalMins = (int)Math.Floor((target - now).TotalMinutes);
        if (totalMins <= 0)
        {
            return string.Empty;
        }

        if (totalMins < 60)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{totalMins}m");
        }

        if (totalMins < 1440)
        {
            int hours = totalMins / 60;
            int mins = totalMins % 60;
            return mins == 0
                ? string.Create(CultureInfo.InvariantCulture, $"{hours}h")
                : string.Create(CultureInfo.InvariantCulture, $"{hours}h {mins}m");
        }

        return string.Create(CultureInfo.InvariantCulture, $"{totalMins / 1440}d");
    }

    /// <summary>"Today 19:30", "Tomorrow 15:15", "Thu 02:30", "Yesterday", "Sat 21 Nov".</summary>
    internal static string When(FootballMatch m) => FormatWhen(m.Kickoff);

    internal static string FormatWhen(DateTime target)
    {
        int dayDiff = (target.Date - DateTime.Today).Days;
        string time = target.ToString("HH:mm", CultureInfo.InvariantCulture);
        return dayDiff switch
        {
            0 => $"Today {time}",
            1 => $"Tomorrow {time}",
            -1 => "Yesterday",
            > 1 and < 7 => $"{target.ToString("ddd", CultureInfo.InvariantCulture)} {time}",
            _ => target.ToString("ddd d MMM", CultureInfo.InvariantCulture),
        };
    }

    internal static IconInfo CrestIcon(FootballService service, string teamId) =>
        service.GetCrestPath(teamId) is { } path ? new IconInfo(path) : new IconInfo("\uE734");

    private static ListItem SourceItem() =>
        new(new OpenUriCommand("Open ESPN Football", FootballService.SourceUrl, new IconInfo("\uE774")))
        {
            Section = "About",
            Title = "Scores from " + FootballService.SourceName,
            Subtitle = "Checked every 15 minutes, and every minute while one of your teams is playing",
            Icon = new IconInfo("\uE72E"),
        };

    private void OnChanged() => RaiseItemsChanged();

    public void Dispose() => _service.Changed -= OnChanged;
}
