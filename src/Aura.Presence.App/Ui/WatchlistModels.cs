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

public sealed class NoticeCard(SyncNotice notice, string siteName) : WatchItem
{
    public override string Id => $"notice:{notice.SiteId}:{notice.Show.Key}";

    public SyncNotice Notice => notice;

    public string Title => $"{notice.Show.Title} isn’t reaching {siteName}";

    public string Text => $"Aura found no match for {WatchRows.SeasonOf(notice.Show, null).ToLowerInvariant()}" +
                          $"{(notice.Episode is { } episode ? $", episode {episode}" : "")}. Pick the show once and later episodes follow.";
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

        return new WatchContext(service.Shows, service.Playing, service.AirOf, MarksOf, nameOf, service.Now, service.WatchedPercent) { Sites = sites };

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
    private const string TrackingCategory = "Tracking";

    private static readonly PageEnd End = new();

    private readonly WatchToolbar _toolbar = new();
    private string _sites = "";

    public WatchlistPage()
    {
        Items.Add(_toolbar);
        _toolbar.Changed += () => Update(App.Current);
    }

    public void Open() => _ = App.Current.Watchlist.RefreshAsync();

    public void Update(App app)
    {
        var service = app.Watchlist;
        var context = ContextOf(service, app.NameOf, IconOf);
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
            .. service.Notices.Take(1).Select(notice => new NoticeCard(notice, service.Sites[notice.SiteId].Name)),
            .. Setup(app),
            _toolbar,
            .. _toolbar.ShowsHistory ? WatchRows.History(context, service.History, _toolbar.Query) : WatchRows.Shows(context, _toolbar.Filter, _toolbar.Query),
            End
        ]);
    }

    public void Tick(App app)
    {
        var service = app.Watchlist;
        _toolbar.ReadText = service.Sites.Count == 0 ? ""
            : service.Reading ? "Reading your lists…"
            : service.ReadAt is not { } read ? "Your lists weren’t read yet"
            : $"Your lists were read {Ago(service.Now - read)}";

        foreach (var row in Items.OfType<ShowRow>().Where(row => row.IsLive))
            row.Tick(service.Now);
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
