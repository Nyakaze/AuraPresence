using System.Windows.Media.Imaging;
using Aura.Presence.App.Watchlist;
using Aura.Presence.Sdk;

namespace Aura.Presence.App.Ui;

public sealed record SearchResult(SiteEntry Entry)
{
    public string Title => Entry.Title;

    public string Detail => string.Join(", ", new[]
    {
        Entry.Kind == MediaKind.Movie ? "Movie" : "TV",
        Entry.Kind == MediaKind.Movie || Entry.Episodes is not { } episodes ? null : WatchRows.Episodes(episodes),
        Entry.Year?.ToString()
    }.OfType<string>());
}

public sealed record HeadLook(string Title, string? PosterUrl, string Facts, string Progress, double Aired, double Watched, bool HasBar, string? NextText)
{
    public string Letter => Posters.Letter(Title);

    public BitmapImage? Poster => Posters.Of(PosterUrl, Posters.PageWidth);
}

public sealed class ShowHead(Show show, HeadLook look, EpisodeRef? next, bool canChange) : WatchItem
{
    public override string Id => "head";

    public Show Show { get; private set; } = show;

    public HeadLook Look { get; private set; } = look;

    public string? NextText => Look.NextText;

    public EpisodeRef? Next { get; private set; } = next;

    public bool CanChange { get; private set; } = canChange;

    public IReadOnlyList<StatusOption> Statuses { get; } =
    [
        .. Enum.GetValues<WatchStatus>().Where(status => show.Kind != MediaKind.Movie || status is WatchStatus.Planning or WatchStatus.Completed or WatchStatus.Dropped)
            .Select(status => new StatusOption(status) { IsChecked = status == show.Status })
    ];

    public override void Take(WatchItem fresh)
    {
        var head = (ShowHead)fresh;
        (Show, Look, Next, CanChange) = (head.Show, head.Look, head.Next, head.CanChange);

        foreach (var option in Statuses)
            option.IsChecked = option.Status == Show.Status;

        foreach (var name in new[] { nameof(Look), nameof(CanChange) })
            Raise(name);
    }
}

public sealed class SiteLine(WatchlistService service, Show show, string siteId, string name, object? icon) : ListRow
{
    private Show _show = show;
    private bool _isPicking;
    private bool _busy;
    private string _query = "";
    private string? _note;
    private IReadOnlyList<SearchResult> _results = [];
    private int _search;

    public override string Id => $"site:{siteId}";

    public string SiteId => siteId;

    public string Name => name;

    public SiteEntry? Entry { get; private set; } = show.Sites.GetValueOrDefault(siteId);

    public string? Trouble { get; private set; } = service.Trouble(show, siteId);

    public SiteMark Mark => new(name, icon, Trouble is not null, name);

    public string Text => Entry switch
    {
        null => "Not on your list",
        { Status: null } => "Found, not on your list yet",
        { Kind: MediaKind.Movie } entry => $"{entry.Status}",
        var entry => $"{entry.Status}, {WatchRows.Episodes(entry.Progress)}"
    };

    public bool CanPick => Entry is null;

    public string OpenText => $"Open on {name}";

    public string SearchLabel => $"Search {name}";

    public bool IsIdle
    {
        get => !_busy;
        private set
        {
            _busy = !value;
            Raise();
        }
    }

    public bool IsPicking
    {
        get => _isPicking;
        set
        {
            if (Set(ref _isPicking, value) && value)
                Query = _show.Title;
        }
    }

    public string Query
    {
        get => _query;
        set
        {
            if (Set(ref _query, value))
                _ = SearchLaterAsync();
        }
    }

    public string? Note
    {
        get => _note;
        private set => Set(ref _note, value);
    }

    public IReadOnlyList<SearchResult> Results
    {
        get => _results;
        private set => Set(ref _results, value);
    }

    public async Task SearchAsync(string text)
    {
        var search = ++_search;
        text = text.Trim();

        if (text.Length == 0 || !service.Sites.TryGetValue(siteId, out var site))
        {
            (Results, Note) = ([], null);
            return;
        }

        Note = Results.Count == 0 ? "Searching…" : Note;
        IReadOnlyList<SearchResult> results = [];
        string? note;

        try
        {
            results = [.. (await site.SearchAsync(text, CancellationToken.None)).Select(entry => new SearchResult(entry))];
            note = results.Count == 0 ? "Nothing found. Try another title." : null;
        }
        catch (Exception exception)
        {
            AppLog.For("Watchlist").Warn($"Searching on {name} failed.", exception);
            note = $"{name} can’t be reached right now.";
        }

        if (search == _search)
            (Results, Note) = (results, note);
    }

    public void Pick(SearchResult result)
    {
        IsPicking = false;
        service.Pick(_show, siteId, result.Entry);
    }

    public async Task<string> RetryAsync()
    {
        IsIdle = false;

        try
        {
            await service.RetryAsync(_show, siteId);
        }
        finally
        {
            IsIdle = true;
        }

        return service.Trouble(service.Find(_show) ?? _show, siteId) switch
        {
            null => $"{name} is up to date",
            _ when service.Find(_show)?.Sites.ContainsKey(siteId) != true => $"Still no match on {name}",
            _ => $"{name} can’t be reached right now"
        };
    }

    public override void Take(WatchItem fresh)
    {
        base.Take(fresh);
        var line = (SiteLine)fresh;
        (_show, Entry, Trouble) = (line._show, line.Entry, line.Trouble);

        foreach (var changed in new[] { nameof(Entry), nameof(Trouble), nameof(Mark), nameof(Text), nameof(CanPick) })
            Raise(changed);
    }

    private async Task SearchLaterAsync()
    {
        var search = ++_search;
        await Task.Delay(TimeSpan.FromSeconds(0.5));

        if (search == _search && IsPicking)
            await SearchAsync(Query);
    }
}

public sealed class EpisodeLine(EpisodeRef episode, string name, string detail, bool canMark) : ListRow
{
    public override string Id => $"episode:{episode.Season}:{episode.Number}";

    public EpisodeRef Episode => episode;

    public int Number => episode.Number;

    public string Name { get; private set; } = name;

    public string Detail { get; private set; } = detail;

    public bool CanMark { get; private set; } = canMark;

    public override void Take(WatchItem fresh)
    {
        base.Take(fresh);
        var line = (EpisodeLine)fresh;

        if ((Name, Detail, CanMark) == (line.Name, line.Detail, line.CanMark))
            return;

        (Name, Detail, CanMark) = (line.Name, line.Detail, line.CanMark);

        foreach (var changed in new[] { nameof(Name), nameof(Detail), nameof(CanMark) })
            Raise(changed);
    }
}

public sealed class ShowPage : ListPage
{
    private static readonly PageEnd End = new();

    private readonly Show _opened;
    private readonly WatchlistService _service;
    private readonly Func<string, string> _nameOf;
    private readonly Func<string, object?> _iconOf;

    public ShowPage(Show show, WatchlistService service, Func<string, string> nameOf, Func<string, object?> iconOf)
    {
        (_opened, Show, _service, _nameOf, _iconOf) = (show, show, service, nameOf, iconOf);
        Update();
    }

    public Show Show { get; private set; }

    public ShowHead Head => Items.OfType<ShowHead>().Single();

    public IReadOnlyList<SiteLine> Sites => [.. Items.OfType<SiteLine>()];

    public IReadOnlyList<EpisodeLine> Episodes => [.. Items.OfType<EpisodeLine>()];

    public void Update()
    {
        Show = _service.Find(_opened) ?? Show;
        var context = ContextOf(_service, _nameOf, _iconOf);
        var air = _service.AirOf(Show);
        var progress = ShowProgress.Of(Show, air);
        var sites = WatchRows.Card(context.Sites.Where(site => Show.Sites.ContainsKey(site.Id) || _service.Expects(Show, site.Id))
            .Select(site => new SiteLine(_service, Show, site.Id, site.Name, site.Icon) { Marks = [] }));

        WatchRows.Show(Items,
        [
            HeadOf(air, progress, context.Now),
            .. sites.Count == 0 ? (WatchItem[])[] : [new GroupHeader("Synced to", ""), .. sites],
            .. EpisodesOf(context, air, progress),
            End
        ]);
    }

    private ShowHead HeadOf(AirInfo? air, ShowProgress progress, DateTimeOffset now)
    {
        var next = WatchRows.NextToMark(Show, progress, air);
        var (aired, watched) = WatchRows.Filled(progress);
        var season = WatchRows.SeasonOf(Show, progress.Season);
        var state = air is null ? null
            : air.NextAt is not null ? air.IsRunning(progress.Left) ? $"Still airing, {LowerFirst(WatchRows.Coming(Show, air, now))}"
                : air.Next?.Season is { } starting && starting == progress.Season ? $"Starts {WhenText.Of(air.NextAt.Value, now)}" : WatchRows.Coming(Show, air, now)
            : air.Aired > 0 && air.Aired >= air.Total ? "All episodes out" : null;
        var count = progress.At == 0 ? "Not started" : $"Episode {progress.At}{(progress.Total is { } total ? $" of {total}" : "")} watched";
        var behind = WatchRows.Behind(Show, progress, air);

        return new ShowHead(Show, new HeadLook(Show.Title, Posters.UrlOf(Show), state is null ? season : $"{season} · {state}",
                behind.Length == 0 ? count : $"{count} · {behind}", aired, watched, Show.Kind != MediaKind.Movie, next is null ? null : $"Mark episode {next.Number} watched"),
            next, _service.Sites.Keys.Any(siteId => _service.Fits(Show, siteId)));
    }

    private static string LowerFirst(string text) => char.ToLowerInvariant(text[0]) + text[1..];

    private IEnumerable<WatchItem> EpisodesOf(WatchContext context, AirInfo? air, ShowProgress progress)
    {
        if (Show.Kind == MediaKind.Movie)
            return [];

        static (int, int) Place(EpisodeRef episode) => (episode.Season ?? 1, episode.Number);
        var seen = Show.History.Where(episode => episode.Episode is not null)
            .GroupBy(episode => (Show.IsAnime ? null : episode.Season, episode.Episode!.Value)).ToDictionary(group => group.Key, group => group.First());
        var past = context.Past.Where(watch => ReferenceEquals(watch.Show, Show)).ToList();
        var titles = air?.Episodes.ToDictionary(episode => Place(new EpisodeRef(episode.Season, episode.Number)), episode => episode.Title) ?? [];
        var playing = context.Playing?.Media is { Episode: { } playingNumber } media && ShowMerger.Match(context.Shows, media) is { } match && match == Show
            ? new EpisodeRef(Show.IsAnime ? null : media.Season, playingNumber) : null;
        var next = progress.NextToWatch;

        IEnumerable<EpisodeRef> aired = Show.IsAnime
            ? Enumerable.Range(1, Math.Max(Math.Max(air?.Aired ?? 0, Show.Progress), Show.Status == WatchStatus.Completed ? Show.Episodes ?? 0 : 0)).Select(number => new EpisodeRef(null, number))
            : air is { Episodes.Count: > 0 }
                ? air.Episodes.Where(episode => episode.AirsAt <= context.Now).Select(episode => new EpisodeRef(episode.Season, episode.Number))
                : seen.Keys.Select(key => new EpisodeRef(key.Item1, key.Item2));

        var seasons = aired.OrderByDescending(Place).GroupBy(episode => episode.Season).ToList();

        return seasons.SelectMany(season => (WatchItem[])
        [
            new GroupHeader(seasons.Count > 1 ? $"Season {season.Key ?? 1}" : "Episodes", ""),
            .. WatchRows.Card(season.Select(LineOf))
        ]);

        EpisodeLine LineOf(EpisodeRef episode)
        {
            var entry = seen.GetValueOrDefault((episode.Season, episode.Number));
            var watched = Show.IsAnime ? episode.Number <= Show.Progress : Show.Status == WatchStatus.Completed || next is null || Place(episode).CompareTo(Place(next)) < 0;
            var title = titles.GetValueOrDefault(Place(episode)) is { Length: > 0 } known ? known : entry?.EpisodeTitle is { Length: > 0 } named ? named : $"Episode {episode.Number}";
            var detail = playing is not null && Place(episode) == Place(playing) ? $"Playing now in {_nameOf(context.Playing!.SourceId)}"
                : !watched && entry is null ? "Not watched"
                : entry is null ? past.FirstOrDefault(watch => (watch.Season ?? 1) == (episode.Season ?? 1) && watch.From <= episode.Number && episode.Number <= watch.To) is { } before
                    ? $"{WatchRows.Day(before.At.LocalDateTime.Date, context.Now, "MMM d")}, on {context.SiteName(before.SiteId)}" : "Watched"
                : $"{WatchRows.Day(entry.At.LocalDateTime.Date, context.Now, "MMM d")}{WatchRows.Where(entry.Source, _nameOf)}";

            return new EpisodeLine(episode, title, detail, !watched && next is not null && Place(episode).CompareTo(Place(next)) > 0 && _service.Sites.Count > 0)
            {
                Marks = entry is null ? [] : context.MarksOf(Show, entry)
            };
        }
    }
}
