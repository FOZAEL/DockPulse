using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using DockPulse.Commands;
using DockPulse.Pages;
using DockPulse.Services;
using Microsoft.CommandPalette.Extensions;
using Microsoft.CommandPalette.Extensions.Toolkit;

namespace DockPulse.DockBands;

/// <summary>Shows the nearest upcoming episode across the user's followed anime list.</summary>
internal sealed partial class AnimeDockBandItem : ListItem, IExtendedAttributesProvider, IDisposable
{
    private readonly AnimeService _service;
    private readonly Timer _displayTimer;
    private readonly bool _initialized;
    private int _displayTimerStarted;

    private readonly Dictionary<string, object> _attributes = new()
    {
        ["Microsoft.CommandPalette.Dock.MaxLabelWidth"] = "40ch",
    };

    public new IDictionary<string, object> GetProperties()
    {
        var merged = new Dictionary<string, object>(_attributes);
        if (base.GetProperties() is { } inherited)
        {
            foreach (var pair in inherited)
            {
                merged.TryAdd(pair.Key, pair.Value);
            }
        }

        return merged;
    }

    public AnimeDockBandItem(AnimeService service, AnimePage page, AnimeAddPage addPage)
        : base(page)
    {
        _service = service;
        _displayTimer = new Timer(_ => Refresh(), null, Timeout.Infinite, Timeout.Infinite);
        MoreCommands =
        [
            new CommandContextItem(new ActionCommand("Refresh Schedule", () => _ = _service.RefreshAsync(), new IconInfo("\uE72C"))),
            new CommandContextItem(addPage) { Title = "Add Anime...", Icon = new IconInfo("\uE710") },
        ];

        _service.Changed += Refresh;
        Refresh();
        _initialized = true;
    }

    // Command Palette reads Title when it shows the band, so AniList isn't contacted until then
    public override string Title
    {
        get
        {
            if (_initialized)
            {
                _service.EnsureStarted();
                if (Interlocked.Exchange(ref _displayTimerStarted, 1) == 0)
                {
                    _displayTimer.Change(TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
                }
            }

            return base.Title;
        }

        set => base.Title = value;
    }

    public void Refresh()
    {
        if (_service.Followed.Count == 0)
        {
            Icon = new IconInfo("\uE8B2");
            Title = "Anime";
            Subtitle = "Add your anime";
            return;
        }

        var next = _service.GetDockAnime();
        if (next is null || !next.NextEpisode.HasValue || !next.NextAirLocal.HasValue)
        {
            Icon = new IconInfo("\uE8B2");
            Title = _service.CheckedAt is null ? "Anime" : "No upcoming ep";
            Subtitle = _service.CheckedAt is null ? "Loading..." : "All caught up";
            return;
        }

        var air = next.NextAirLocal.Value;
        string when = FootballPage.FormatWhen(air);
        string countdown = FootballPage.FormatCountdown(air, DateTime.Now);

        Icon = AnimePage.CoverIcon(_service, next);
        Title = string.Create(CultureInfo.InvariantCulture, $"{Truncate(next.ShortTitle, 14)} • Ep {next.NextEpisode.Value}");
        Subtitle = string.IsNullOrEmpty(countdown) ? when : $"{when} • {countdown}";
    }

    private static string Truncate(string value, int maxLen) =>
        value.Length <= maxLen ? value : $"{value[..(maxLen - 1)].TrimEnd()}…";

    public void Dispose()
    {
        _service.Changed -= Refresh;
        _displayTimer.Dispose();
    }
}
