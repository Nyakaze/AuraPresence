using Aura.Presence.Sdk;

namespace Aura.Presence.App.Watchlist;

public sealed record PendingChange(Show Show, string Text, IReadOnlyList<string> SiteIds);

public sealed partial class WatchlistService
{
    public const string ByHand = "By hand";

    private static readonly TimeSpan UndoTime = TimeSpan.FromSeconds(6);

    private readonly List<Change> _unfinished = [];
    private readonly Dictionary<(string SiteId, TitleKey Show), WatchStatus> _unsentStatuses = [];
    private Change? _waiting;
    private ITimer? _undoTimer;
    private Task _sending = Task.CompletedTask;

    public PendingChange? Pending
    {
        get
        {
            lock (_gate)
                return _waiting is { } change ? new PendingChange(change.Show, change.Text, change.SiteIds) : null;
        }
    }

    public Show? Find(Show show) => Shows.FirstOrDefault(other => IsSame(other, show));

    public bool Fits(Show show, string siteId) => _sites.TryGetValue(siteId, out var site) && (show.IsAnime || !site.AnimeOnly);

    public void MarkWatched(Show show, EpisodeRef upTo)
    {
        var sites = FittingSites(show);
        Wait(new Change(show, $"Episode {upTo.Number} marked{On(sites)}", sites)
        {
            UpTo = upTo,
            Marked = Missing(show.IsAnime, show.Progress, show.LastWatched, show.Next, upTo, AirOf(show))
        });
    }

    public void SetStatus(Show show, WatchStatus status)
    {
        var sites = FittingSites(show);
        Wait(new Change(show, $"Moved to {status}{On(sites)}", sites) { Status = status });
    }

    public void Pick(Show show, string siteId, SiteEntry entry)
    {
        var upTo = Reached(show, siteId);
        var replaced = show.Keys.ToDictionary(key => key, key => store.Pick(key, siteId));

        Wait(new Change(show, $"{(upTo is null ? "" : $"Episode {upTo.Number} marked{On([siteId])}. ")}Aura remembers this show.", [siteId])
        {
            UpTo = upTo,
            Status = upTo is null && entry.Status is null ? show.Status : null,
            Picked = entry,
            Revert = () =>
            {
                foreach (var (key, pick) in replaced)
                    store.SetPick(key, siteId, pick);
            }
        }, () =>
        {
            foreach (var key in replaced.Keys)
                store.SetPick(key, siteId, entry.Id);
        });
    }

    public Task RetryAsync(Show show, string siteId)
    {
        var upTo = Reached(show, siteId);
        WatchStatus? unsent;

        lock (_gate)
            unsent = UnsentStatus(show, siteId);

        return Send(new Change(show, "", [siteId]) { UpTo = upTo, Status = unsent ?? (upTo is null ? show.Status : null) });
    }

    public void Undo()
    {
        Change? dropped;

        lock (_gate)
            dropped = Take();

        dropped?.Revert?.Invoke();
        Invalidate();
    }

    public Task FlushAsync()
    {
        lock (_gate)
            return Take() is { } change ? Send(change) : _sending;
    }

    private static bool IsSame(Show one, Show other)
    {
        var shared = one.Sites.Where(site => other.Sites.ContainsKey(site.Key)).ToList();

        return shared.Count > 0
            ? shared.Any(site => other.Sites[site.Key].Id == site.Value.Id)
            : one.Kind == other.Kind && one.Keys.Intersect(other.Keys).Any();
    }

    private static IReadOnlyList<EpisodeRef> Missing(bool isAnime, int progress, EpisodeRef? last, EpisodeRef? next, EpisodeRef upTo, AirInfo? airs)
    {
        if (isAnime)
            return [.. Enumerable.Range(progress + 1, Math.Max(0, upTo.Number - progress)).Select(number => new EpisodeRef(null, number))];

        static (int, int) Place(EpisodeRef episode) => (episode.Season ?? 1, episode.Number);
        var start = next is not null ? Place(next) : last is not null ? (last.Season ?? 1, last.Number + 1) : (1, 1);
        var end = Place(upTo);

        if (start.CompareTo(end) > 0)
            return [];

        if (airs is { Episodes.Count: > 0 })
            return [.. airs.Episodes.Where(episode => (episode.Season, episode.Number).CompareTo(start) >= 0 && (episode.Season, episode.Number).CompareTo(end) <= 0)
                .Select(episode => new EpisodeRef(episode.Season, episode.Number))];

        return start.Item1 == end.Item1
            ? [.. Enumerable.Range(start.Item2, end.Item2 - start.Item2 + 1).Select(number => new EpisodeRef(end.Item1, number))]
            : [upTo];
    }

    private static EpisodeRef? Reached(Show show, string siteId)
    {
        if (show.Kind == MediaKind.Movie)
            return null;

        var failed = show.History.FirstOrDefault(episode => episode.Sites.GetValueOrDefault(siteId) is SyncOutcome.Failed or SyncOutcome.NoMatch);

        if (show.IsAnime)
            return Math.Max(show.Progress, failed?.Episode ?? 0) is > 0 and var number ? new EpisodeRef(null, number) : null;

        EpisodeRef?[] places = [show.LastWatched, failed?.Episode is { } episode ? new EpisodeRef(failed.Season ?? 1, episode) : null];

        return places.OfType<EpisodeRef>().OrderByDescending(place => (place.Season ?? 1, place.Number)).FirstOrDefault();
    }

    private static Show Apply(Show show, Change change, AirInfo? airs)
    {
        if (change.Picked is { } picked)
            return show with { Sites = new Dictionary<string, SiteEntry>(show.Sites) { [change.SiteIds[0]] = picked } };

        if (change is { UpTo: { } upTo, Marked.Count: > 0 })
        {
            var completes = show.IsAnime && upTo.Number >= show.Episodes;
            var next = show.IsAnime ? completes ? null : new EpisodeRef(null, upTo.Number + 1)
                : airs?.Episodes.FirstOrDefault(episode => (episode.Season, episode.Number).CompareTo((upTo.Season ?? 1, upTo.Number)) > 0) is { } following
                    ? new EpisodeRef(following.Season, following.Number) : null;

            return show with
            {
                Progress = show.IsAnime ? Math.Max(show.Progress, upTo.Number) : show.Progress + change.Marked.Count,
                LastWatched = upTo,
                Next = next,
                Status = completes ? WatchStatus.Completed : WatchStatus.Watching
            };
        }

        return change.Status == WatchStatus.Completed && show.Episodes is { } total
            ? show with { Status = WatchStatus.Completed, Progress = total, Next = null }
            : show with { Status = change.Status ?? show.Status };
    }

    private static SiteChange? ChangeFor(SiteEntry entry, Change change, AirInfo? airs)
    {
        var show = change.Show;

        if (change.UpTo is { } upTo)
        {
            var watched = Missing(show.IsAnime, entry.Progress, entry.LastWatched, entry.Next, upTo, airs);
            var completes = show.IsAnime && upTo.Number >= (entry.Episodes ?? show.Episodes ?? airs?.Total);
            var wanted = change.Marked.Count > 0 ? WatchStatus.Watching : show.Status;
            var status = change.Status ?? (completes ? WatchStatus.Completed : entry.Status == wanted || entry.Status == WatchStatus.Completed ? null : wanted);

            if (watched.Count > 0)
                return new SiteChange(status, show.IsAnime ? upTo.Number : entry.Progress + watched.Count, watched);

            if (change.Status is null && entry.Status is not null)
                return null;

            return status is null || status == entry.Status ? null : new SiteChange(status, null, []);
        }

        var total = change.Status == WatchStatus.Completed && show.Kind != MediaKind.Movie ? entry.Episodes ?? show.Episodes : null;
        var progress = total > entry.Progress ? total : null;

        return change.Status == entry.Status && progress is null ? null : new SiteChange(change.Status, progress, []);
    }

    private static NowPlaying MediaOf(Show show, EpisodeRef? episode)
    {
        var watched = show.History.FirstOrDefault();

        return new NowPlaying
        {
            Title = watched?.Title ?? show.Title,
            Kind = show.Kind,
            Season = episode?.Season ?? watched?.Season ?? (show.Key.Season == TitleKey.WholeSeries ? null : show.Key.Season),
            Episode = episode?.Number,
            Ids = show.Ids,
            Genres = show.IsAnime ? ["Anime"] : [],
            PosterUrl = show.PosterUrl
        };
    }

    private string[] FittingSites(Show show) => [.. _sites.Keys.Where(siteId => Fits(show, siteId)).Order(StringComparer.Ordinal)];

    private string On(IReadOnlyList<string> siteIds)
    {
        var names = siteIds.Select(siteId => _sites.GetValueOrDefault(siteId)?.Name ?? siteId).ToList();

        return names.Count switch
        {
            0 => "",
            1 => $" on {names[0]}",
            _ => $" on {string.Join(", ", names.SkipLast(1))} and {names[^1]}"
        };
    }

    private WatchStatus? UnsentStatus(Show show, string siteId) =>
        show.Keys.Select(key => _unsentStatuses.TryGetValue((siteId, key), out var status) ? status : (WatchStatus?)null).FirstOrDefault(status => status is not null);

    private void Wait(Change change, Action? begin = null)
    {
        lock (_gate)
        {
            if (Take() is { } earlier)
                Send(earlier);

            begin?.Invoke();
            _waiting = change;
            _undoTimer = _time.CreateTimer(_ => FlushAsync(), null, UndoTime, Timeout.InfiniteTimeSpan);
        }

        Invalidate();
    }

    private Change? Take()
    {
        var change = _waiting;
        _waiting = null;
        _undoTimer?.Dispose();
        _undoTimer = null;

        return change;
    }

    private Task Send(Change change)
    {
        lock (_gate)
        {
            _unfinished.Add(change);
            var earlier = _sending;
            _sending = Task.Run(async () =>
            {
                await earlier;

                try
                {
                    await SendAsync(change);
                }
                catch (Exception exception)
                {
                    _log.Error($"Changing '{change.Show.Title}' failed.", exception);
                }

                lock (_gate)
                    _unfinished.Remove(change);

                Invalidate();
            });

            return _sending;
        }
    }

    private async Task SendAsync(Change change)
    {
        var now = _time.GetUtcNow();
        var marked = store.Add([.. change.Marked.Select(episode =>
        {
            var media = MediaOf(change.Show, episode);
            return Watched(media, ByHand) with { Season = media.Season, IsAnime = change.Show.IsAnime, At = now };
        })]);
        var outcomes = await Task.WhenAll(change.SiteIds.Select(async siteId => (SiteId: siteId, Outcome: await SendAsync(siteId, change, marked))));

        foreach (var (siteId, outcome) in outcomes)
        {
            if (change.UpTo is not null)
                store.SetOutcome(marked.Count > 0 ? marked : Find(change.Show)?.History.Take(1).ToList() ?? [], siteId, outcome);

            lock (_gate)
            {
                foreach (var key in change.Show.Keys)
                {
                    if (outcome is SyncOutcome.Failed && change.Status is { } status)
                        _unsentStatuses[(siteId, key)] = status;
                    else
                        _unsentStatuses.Remove((siteId, key));
                }
            }
        }
    }

    private async Task<SyncOutcome> SendAsync(string siteId, Change change, IReadOnlyList<WatchedEpisode> marked)
    {
        if (!_sites.TryGetValue(siteId, out var site))
            return SyncOutcome.Failed;

        try
        {
            var known = change.Picked ?? Find(change.Show)?.Sites.GetValueOrDefault(siteId) ?? change.Show.Sites.GetValueOrDefault(siteId);
            var entry = known is null
                ? await site.FindAsync(MediaOf(change.Show, change.UpTo), CancellationToken.None)
                : store.Lists.GetValueOrDefault(siteId)?.Entries.FirstOrDefault(listed => listed.Id == known.Id) ?? known;

            if (entry is null)
                return SyncOutcome.NoMatch;

            if (known is null)
                store.Add([.. marked.Select(episode => episode with { Ids = entry.Ids })]);

            if (ChangeFor(entry, change, AirOf(change.Show)) is not { } next)
                return SyncOutcome.AlreadyThere;

            var saved = await site.SaveAsync(entry, next, CancellationToken.None);
            Keep(siteId, saved);
            _log.Info($"Changed '{entry.Title}' on {site.Name}: status {next.Status?.ToString() ?? "as it was"}, " +
                      $"progress {next.Progress?.ToString() ?? "as it was"}; now {saved.Status} at {saved.Progress}.");

            return SyncOutcome.Synced;
        }
        catch (Exception exception)
        {
            _log.Warn($"Couldn't change '{change.Show.Title}' on {site.Name}.", exception);

            return SyncOutcome.Failed;
        }
    }

    private sealed record Change(Show Show, string Text, IReadOnlyList<string> SiteIds)
    {
        public WatchStatus? Status { get; init; }

        public EpisodeRef? UpTo { get; init; }

        public IReadOnlyList<EpisodeRef> Marked { get; init; } = [];

        public SiteEntry? Picked { get; init; }

        public Action? Revert { get; init; }
    }
}
