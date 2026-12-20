using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Media;
using Aura.Presence.App.Plugins;
using Aura.Presence.App.Watchlist;
using Aura.Presence.Sdk;

namespace Aura.Presence.App.Ui;

public sealed class ProgressTrack : FrameworkElement
{
    public static readonly DependencyProperty AiredProperty =
        DependencyProperty.Register(nameof(Aired), typeof(double), typeof(ProgressTrack), new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty WatchedProperty =
        DependencyProperty.Register(nameof(Watched), typeof(double), typeof(ProgressTrack), new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public double Aired
    {
        get => (double)GetValue(AiredProperty);
        set => SetValue(AiredProperty, value);
    }

    public double Watched
    {
        get => (double)GetValue(WatchedProperty);
        set => SetValue(WatchedProperty, value);
    }

    protected override void OnRender(DrawingContext drawing)
    {
        foreach (var (brush, share) in new[] { ("Overlay", 1), ("Aired", Aired), ("Action", Watched) })
            drawing.DrawRectangle((Brush)FindResource(brush), null, new Rect(0, 0, ActualWidth * Math.Clamp(share, 0, 1), ActualHeight));
    }
}

public sealed class StatusOption(WatchStatus status) : Observable
{
    private int _count;
    private bool _isChecked;

    public WatchStatus Status => status;

    public int Count
    {
        get => _count;
        set => Set(ref _count, value);
    }

    public bool IsChecked
    {
        get => _isChecked;
        set
        {
            _isChecked = value;
            Raise();
        }
    }
}

public sealed class NoticeCard(IReadOnlyList<SyncNotice> notices, string siteName) : WatchItem
{
    private const int NamedShows = 3;

    private bool _isIdle = true;

    public override string Id { get; } = notices[0].IsFailure ? $"failed:{notices[0].SiteId}" : $"notice:{notices[0].SiteId}:{notices[0].Show.Key}";

    public IReadOnlyList<SyncNotice> Notices { get; private set; } = notices;

    public string SiteName => siteName;

    public bool IsIdle
    {
        get => _isIdle;
        set => Set(ref _isIdle, value);
    }

    public string Title => Notices.Count == 1 ? $"{Notices[0].Show.Title} isn’t reaching {siteName}" : $"{Notices.Count} shows aren’t reaching {siteName}";

    public string Button => Notices[0].IsFailure ? "Try again" : "Pick the show";

    public string Text => Notices switch
    {
        [{ IsFailure: false, Show: var show, Episode: var episode }] => $"Aura found no match for {WatchRows.SeasonOf(show, null).ToLowerInvariant()}" +
            $"{(episode is { } number ? $", episode {number}" : "")}. Pick the show once and later episodes follow.",
        [{ Episode: { } number }] => $"Episode {number} didn’t arrive.",
        [_] => "The last change didn’t arrive.",
        _ => string.Join(", ", Notices.Take(NamedShows).Select(notice => notice.Show.Title)) + (Notices.Count > NamedShows ? $" and {Notices.Count - NamedShows} more" : "")
    };

    public override void Take(WatchItem fresh)
    {
        Notices = ((NoticeCard)fresh).Notices;

        foreach (var name in new[] { nameof(Title), nameof(Text) })
            Raise(name);
    }
}

public sealed class SetupCard(string title, string text, string button, string? pluginId) : WatchItem
{
    public override string Id => $"setup:{pluginId}:{text}";

    public string Title => title;

    public string Text => text;

    public string Button => button;

    public string? PluginId => pluginId;
}

public sealed class WatchToolbar : WatchItem
{
    private bool _showsHistory;
    private string _query = "";
    private string _readText = "";
    private bool _showsSeason;
    private WatchView _view;
    private WatchStatus _filter;

    public event Action? Changed;

    public override string Id => "toolbar";

    public IReadOnlyList<StatusOption> Statuses { get; } = [.. Enum.GetValues<WatchStatus>().Select(status => new StatusOption(status) { IsChecked = status == WatchStatus.Watching })];

    public bool ShowsHistory
    {
        get => _showsHistory;
        set
        {
            if (Set(ref _showsHistory, value))
                Changed?.Invoke();
        }
    }

    public string Query
    {
        get => _query;
        set
        {
            if (Set(ref _query, value))
                Check();
        }
    }

    public WatchStatus Filter => _filter;

    public bool CanShowSeason => _filter == WatchStatus.Watching && _query.Trim().Length == 0;

    public bool ShowsSeason
    {
        get => _showsSeason;
        set
        {
            if (Set(ref _showsSeason, value))
                Changed?.Invoke();
        }
    }

    public WatchView View
    {
        get => _view;
        set
        {
            if (!Set(ref _view, value))
                return;

            foreach (var name in new[] { nameof(ShowsCovers), nameof(ShowsLines), nameof(ShowsLarge) })
                Raise(name);

            Changed?.Invoke();
        }
    }

    public bool ShowsCovers => _view == WatchView.Covers;

    public bool ShowsLines => _view == WatchView.Lines;

    public bool ShowsLarge => _view == WatchView.Large;

    public string ReadText
    {
        get => _readText;
        set => Set(ref _readText, value);
    }

    public void Choose(WatchStatus status)
    {
        _filter = status;
        _query = "";
        Raise(nameof(Query));
        Check();
    }

    private void Check()
    {
        foreach (var option in Statuses)
            option.IsChecked = _query.Trim().Length == 0 && option.Status == _filter;

        Raise(nameof(CanShowSeason));

        Changed?.Invoke();
    }
}

public abstract class ListPage : Observable
{
    public ObservableCollection<WatchItem> Items { get; } = [];

    public double Offset { get; set; }

    public static WatchContext ContextOf(WatchlistService service, Func<string, string> nameOf, Func<string, object?> iconOf)
    {
        var sites = service.Sites.OrderBy(site => site.Key, StringComparer.Ordinal).Select(site => (Id: site.Key, site.Value.Name, Icon: iconOf(site.Key))).ToList();

        return new WatchContext(service.Shows, service.Playing, service.AirOf, MarksOf, nameOf, service.Now) { Sites = sites, Past = service.Past };

        IReadOnlyList<SiteMark> MarksOf(Show show, WatchedEpisode? episode)
        {
            var marks = new List<SiteMark>();

            foreach (var (siteId, name, icon) in sites)
            {
                var entry = show.Sites.GetValueOrDefault(siteId);
                var trouble = service.Trouble(show, siteId);

                if (episode is null)
                {
                    if (entry is not null || trouble is not null)
                        marks.Add(new SiteMark(name, icon, trouble is not null, trouble is not null ? $"{name}: {trouble}"
                            : entry!.Progress < show.Progress ? $"{name} is at episode {entry.Progress}" : $"{name} is up to date"));
                }
                else if (episode.Sites.TryGetValue(siteId, out var outcome) && outcome != SyncOutcome.Skipped && service.Expects(show, siteId))
                {
                    var bad = outcome is SyncOutcome.Failed or SyncOutcome.NoMatch && (show.IsAnime ? !(entry?.Progress >= episode.Episode) : trouble is not null);
                    marks.Add(new SiteMark(name, icon, bad, bad ? $"Not on {name}" : $"Synced to {name}"));
                }
            }

            return marks;
        }
    }

    public static object IconOf(string pluginId) =>
        App.Current.Host.Plugins.FirstOrDefault(plugin => plugin.Id == pluginId) is { } loaded ? Icons.GetValue(loaded, PluginIcon) : Application.Current.FindResource("G.Puzzle");

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<LoadedPlugin, object> Icons = [];

    private static object PluginIcon(LoadedPlugin loaded) => PluginItem.IconOf(loaded.Plugin);
}

public sealed class WatchlistPage : ListPage
{
    public const string TrackingCategory = "Tracking";

    private const int LinesAtOnce = 200;

    private static readonly PageEnd End = new();

    private readonly WatchToolbar _toolbar = new();
    private string _sites = "";
    private int _lines = LinesAtOnce;

    public WatchlistPage()
    {
        Items.Add(_toolbar);
        _toolbar.ShowsSeason = App.Current.SeasonOnTop;
        _toolbar.View = App.Current.WatchView;
        _toolbar.Changed += () =>
        {
            _lines = LinesAtOnce;
            App.Current.SeasonOnTop = _toolbar.ShowsSeason;
            App.Current.WatchView = _toolbar.View;
            Update(App.Current);
        };
    }

    public void Open() => _ = App.Current.Watchlist.RefreshAsync();

    public void ShowOlder()
    {
        if (!_toolbar.ShowsHistory || Items.OfType<HistoryRow>().Count() < _lines)
            return;

        _lines += LinesAtOnce;
        Update(App.Current);
    }

    public void Update(App app)
    {
        var service = app.Watchlist;
        var context = ContextOf(service, app.NameOf, IconOf) with { SeasonOnTop = _toolbar.ShowsSeason, View = _toolbar.View };
        var sites = string.Join(',', service.Sites.Keys.Order(StringComparer.Ordinal));

        if (sites != _sites)
        {
            _sites = sites;
            Open();
        }

        foreach (var option in _toolbar.Statuses)
            option.Count = context.Shows.Count(show => show.Status == option.Status);

        Tick(app);
        WatchRows.Show(Items,
        [
            .. Notices(service),
            .. Setup(app),
            _toolbar,
            .. _toolbar.ShowsHistory ? WatchRows.History(context, service.History, _toolbar.Query, _lines) : WatchRows.Shows(context, _toolbar.Filter, _toolbar.Query),
            End
        ]);
    }

    public void Tick(App app)
    {
        var service = app.Watchlist;
        _toolbar.ReadText = service.Sites.Count == 0 ? ""
            : service.Reading ? "Reading your lists…"
            : _toolbar.ShowsHistory && service.ReadingPast ? "Reading your old watch dates…"
            : service.ReadAt is not { } read ? "Your lists weren’t read yet"
            : $"Your lists were read {Ago(service.Now - read)}";
    }

    private static string Ago(TimeSpan age) => age switch
    {
        { TotalMinutes: < 1 } => "just now",
        { TotalMinutes: < 2 } => "1 minute ago",
        { TotalHours: < 1 } => $"{(int)age.TotalMinutes} minutes ago",
        { TotalHours: < 2 } => "1 hour ago",
        { TotalDays: < 1 } => $"{(int)age.TotalHours} hours ago",
        { TotalDays: < 2 } => "yesterday",
        _ => $"{(int)age.TotalDays} days ago"
    };

    private static IEnumerable<NoticeCard> Notices(WatchlistService service)
    {
        var notices = service.Notices;
        NoticeCard CardOf(IReadOnlyList<SyncNotice> about) => new(about, service.Sites.GetValueOrDefault(about[0].SiteId)?.Name ?? about[0].SiteId);

        return notices.Where(notice => notice.IsFailure).GroupBy(notice => notice.SiteId).Select(failed => CardOf([.. failed]))
            .Concat(notices.Where(notice => !notice.IsFailure).Take(1).Select(notice => CardOf([notice])));
    }

    private static IEnumerable<SetupCard> Setup(App app)
    {
        var silent = app.Host.Plugins.Where(plugin => plugin.Enabled && plugin.Manifest?.Category == TrackingCategory && !app.Watchlist.Sites.ContainsKey(plugin.Id)).ToList();

        foreach (var plugin in silent)
        {
            var name = plugin.Plugin.DisplayName;
            yield return new SetupCard(name, plugin.Context.Health == PluginHealth.Healthy || app.UpdateFor(plugin) is not null
                ? $"Update {name} to see its list here."
                : plugin.Context.HealthMessage ?? "Not signed in yet.", "Open", plugin.Id);
        }

        if (silent.Count == 0 && app.Watchlist.Sites.Count == 0)
            yield return new SetupCard("Connect your lists", "Install AniList Sync, MyAnimeList Sync or Simkl Sync to see them here.", "Open Marketplace", null);
    }
}
