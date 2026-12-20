using System.Collections.Immutable;
using Aura.Presence.Sdk;

namespace Aura.Presence.App.Watchlist;

public sealed record SyncNotice(Show Show, string SiteId, int? Episode, bool IsFailure);

public sealed partial class WatchlistService(WatchStore store, AirDates? air = null, TimeProvider? time = null)
{
    private const int DefaultPercent = 80;

    private static readonly TimeSpan FreshFor = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan PastFreshFor = TimeSpan.FromDays(1);

    private readonly AppLog _log = AppLog.For("Watchlist");
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, (TitleKey Show, int? Episode, int Ids)> _counted = [];
    private readonly Dictionary<string, MediaUpdate> _playing = [];
    private readonly HashSet<string> _unread = [];
    private readonly HashSet<(string SiteId, TitleKey Show)> _quietStatuses = [];
    private readonly Dictionary<string, List<SiteEntry>> _keptWhileReading = [];
    private ImmutableDictionary<string, IWatchSite> _sites = ImmutableDictionary<string, IWatchSite>.Empty;
    private IReadOnlyList<Show>? _shows;
    private (IReadOnlyList<Show>? Of, IReadOnlyList<SeenBefore> Seen) _past;
    private Task? _reading;
    private Task? _readingPast;

    public event Action? Changed;

    public IReadOnlyDictionary<string, IWatchSite> Sites => _sites;

    public int WatchedPercent => _sites.Values.Select(site => site.WatchedPercent).DefaultIfEmpty(DefaultPercent).Min();

    public IReadOnlyList<Show> Shows
    {
        get
        {
            lock (_gate)
                return _shows ??= Current();
        }
    }

    public IReadOnlyList<SeenBefore> Past
    {
        get
        {
            lock (_gate)
            {
                if (_past.Of != Shows)
                    _past = (Shows, PastWatches.Combine(Shows, store.Past));

                return _past.Seen;
            }
        }
    }

    public IReadOnlyList<SyncNotice> Notices =>
        [.. Shows.SelectMany(show => _sites.Keys
            .Where(siteId => NeedsAttention(show, siteId) && !IsQuiet(show, siteId))
            .Select(siteId => new SyncNotice(show, siteId, HasUnsentStatus(show, siteId) ? null : LastSeen(show, siteId)?.Episode, !IsMissing(show, siteId))))];

    public MediaUpdate? Playing
    {
        get
        {
            lock (_gate)
                return _playing.Values.OrderByDescending(update => update.Media!.State == PlaybackState.Playing).ThenByDescending(update => update.At).FirstOrDefault();
        }
    }

    public bool Reading => _reading is not null;

    public bool ReadingPast => _readingPast is not null;

    public DateTimeOffset? ReadAt => store.Lists
        .Where(list => _sites.ContainsKey(list.Key) && list.Value.ReadAt > DateTimeOffset.MinValue).Select(list => (DateTimeOffset?)list.Value.ReadAt).Min();

    public AirInfo? AirOf(Show show) => air?.For(show);

    public async Task LoadAirAsync(params IReadOnlyCollection<Show> shows)
    {
        if (air is null)
            return;

        await air.LoadAsync(shows, CancellationToken.None);
        Changed?.Invoke();
    }

    public Task RefreshAsync(bool force = false)
    {
        lock (_gate)
        {
            if (!Reading)
                _reading = Task.Run(() => ReadAsync(force));

            return _reading!;
        }
    }

    public Task ReadPastAsync()
    {
        lock (_gate)
        {
            if (_readingPast is null && PastDue() is { Length: > 0 } due)
                _readingPast = Task.Run(() => ReadPastAsync(due));

            return _readingPast ?? Task.CompletedTask;
        }
    }

    public bool NeedsAttention(Show show, string siteId) => Trouble(show, siteId) is not null;

    public string? Trouble(Show show, string siteId) =>
        IsMissing(show, siteId) ? "No match found for this show"
        : HasUnsentStatus(show, siteId) || HasFailed(show, siteId)
            ? "The last change didn’t arrive" : null;

    public bool Expects(Show show, string siteId) =>
        _sites.TryGetValue(siteId, out var site) &&
        (!site.AnimeOnly || show.IsAnime || show.Sites.Keys.Any(other => _sites.TryGetValue(other, out var known) && known.AnimeOnly));

    public IReadOnlyList<WatchedEpisode> History => store.History;

    public DateTimeOffset Now => _time.GetLocalNow();

    public void Dismiss(SyncNotice notice)
    {
        var name = notice.IsFailure && LastSeen(notice.Show, notice.SiteId) is { } failed ? FailureName(notice.SiteId, failed) : notice.SiteId;

        foreach (var key in notice.Show.Keys)
        {
            if (!notice.IsFailure || HasFailed(notice.Show, notice.SiteId))
                store.Dismiss(key, name);

            lock (_gate)
                _quietStatuses.Add((notice.SiteId, key));
        }

        Changed?.Invoke();
    }

    public IWatchlist For(string pluginId) => new PluginWatchlist(this, pluginId);

    public void Remove(string pluginId)
    {
        if (ImmutableInterlocked.TryRemove(ref _sites, pluginId, out _))
            Invalidate();
    }

    public ValueTask SeeAsync(MediaUpdate update)
    {
        if (update.Media is not { Season: not 0 } media || media is not ({ Kind: MediaKind.Movie } or { Kind: MediaKind.Episode, Episode: not null }))
        {
            bool stopped;

            lock (_gate)
            {
                _counted.Remove(update.SourceId);
                stopped = _playing.Remove(update.SourceId);
            }

            if (stopped)
                Changed?.Invoke();

            return ValueTask.CompletedTask;
        }

        MediaUpdate? before;

        lock (_gate)
        {
            before = _playing.GetValueOrDefault(update.SourceId);
            _playing[update.SourceId] = update;
        }

        if (before?.Media is not { } last || (last.Title, last.Season, last.Episode, last.State) != (media.Title, media.Season, media.Episode, media.State))
            Changed?.Invoke();

        if (media is not { Position: { } position, Duration: { } duration } || duration <= TimeSpan.Zero || position / duration * 100 < WatchedPercent)
            return ValueTask.CompletedTask;

        var counted = (TitleKey.Of(media.Title, media.Season), media.Episode, media.Ids.Count);

        lock (_gate)
        {
            if (_counted.TryGetValue(update.SourceId, out var previous) && previous == counted)
                return ValueTask.CompletedTask;

            _counted[update.SourceId] = counted;
        }

        store.Add([WatchedEpisode.Of(media, update.SourceId, _time.GetUtcNow())]);
        Invalidate();

        return ValueTask.CompletedTask;
    }

    private void Register(string pluginId, IWatchSite site)
    {
        ImmutableInterlocked.AddOrUpdate(ref _sites, pluginId, site, (_, _) => site);

        lock (_gate)
            _unread.Add(pluginId);

        Invalidate();
    }

    private void Remove(string pluginId, IWatchSite site)
    {
        if (_sites.TryGetValue(pluginId, out var current) && current == site)
            Remove(pluginId);
    }

    private void Report(string pluginId, SyncReport report)
    {
        var media = report.Entry is { } entry ? report.Media with { Ids = entry.Ids.Concat(report.Media.Ids).DistinctBy(id => id.Key).ToDictionary() } : report.Media;
        store.SetOutcome(store.Add([WatchedEpisode.Of(media, "", _time.GetUtcNow())]), pluginId, report.Outcome);
        _log.Info($"'{media.Title}' season {media.Season?.ToString() ?? "-"} episode {media.Episode?.ToString() ?? "-"} on {pluginId}: {report.Outcome}" +
                  $"{(report.Message is null ? "" : $" ({report.Message})")}.");

        if (report.Entry is { } synced)
            Keep(pluginId, synced);

        Invalidate();
    }

    private IReadOnlyList<Show> Current()
    {
        var shows = ShowMerger.Merge(store.Lists.Where(list => _sites.ContainsKey(list.Key)).ToDictionary(), store.History, store.Pick);

        return _unfinished.Concat(_waiting is null ? [] : [_waiting]).Aggregate(shows, (current, change) =>
            Find(current, change.Show) is { } target ? [.. current.Select(show => ReferenceEquals(show, target) ? Apply(show, change, AirOf(show)) : show)] : current);
    }

    private async Task ReadAsync(bool force)
    {
        var now = _time.GetUtcNow();
        KeyValuePair<string, IWatchSite>[] due;

        lock (_gate)
            due = [.. _sites.Where(site => force || _unread.Contains(site.Key) || !store.Lists.TryGetValue(site.Key, out var list) || now - list.ReadAt > FreshFor)];

        if (due.Length > 0)
            Changed?.Invoke();

        try
        {
            await Task.WhenAll(due.Select(site => ReadAsync(site.Key, site.Value)));
            await LoadAirAsync([.. Shows.Where(show => show.Status == WatchStatus.Watching)]);
        }
        finally
        {
            lock (_gate)
                _reading = null;

            _ = ReadPastAsync();
            Changed?.Invoke();
        }
    }

    private KeyValuePair<string, IWatchSite>[] PastDue() =>
        [.. _sites.Where(site => !store.Past.TryGetValue(site.Key, out var past) || _time.GetUtcNow() - past.ReadAt > PastFreshFor)];

    private async Task ReadPastAsync(KeyValuePair<string, IWatchSite>[] due)
    {
        try
        {
            await Task.WhenAll(due.Select(site => ReadPastAsync(site.Key, site.Value)));
        }
        finally
        {
            lock (_gate)
                _readingPast = null;

            Changed?.Invoke();
        }
    }

    private async Task ReadPastAsync(string siteId, IWatchSite site)
    {
        try
        {
            var now = _time.GetUtcNow();
            var watches = await site.PastAsync(store.Past.GetValueOrDefault(siteId)?.ReadAt - PastFreshFor, CancellationToken.None);

            if (watches.Count == 0 && !store.Past.ContainsKey(siteId))
                return;

            lock (_gate)
            {
                if (_sites.GetValueOrDefault(siteId) != site)
                    return;

                store.AddPast(siteId, new PastList(now, watches));
            }

            _log.Info($"Read {watches.Count} old watch dates from {site.Name}.");
            Invalidate();
        }
        catch (Exception exception)
        {
            _log.Warn($"Couldn't read the old watch dates on {site.Name}; Aura tries again when the Watchlist opens.", exception);
        }
    }

    private async Task ReadAsync(string siteId, IWatchSite site)
    {
        lock (_gate)
            _keptWhileReading[siteId] = [];

        try
        {
            var entries = await site.ReadAsync(CancellationToken.None);

            lock (_gate)
            {
                if (_sites.GetValueOrDefault(siteId) != site)
                    return;

                store.SetList(siteId, _keptWhileReading[siteId].Aggregate(new SiteList(_time.GetUtcNow(), entries), With));
                _unread.Remove(siteId);
            }

            Invalidate();
        }
        catch (Exception exception)
        {
            _log.Warn($"Couldn't read the list on {site.Name}; keeping the last one.", exception);
        }
        finally
        {
            lock (_gate)
                _keptWhileReading.Remove(siteId);
        }
    }

    private void Keep(string siteId, SiteEntry entry)
    {
        lock (_gate)
        {
            store.SetList(siteId, With(store.Lists.GetValueOrDefault(siteId) ?? new SiteList(DateTimeOffset.MinValue, []), entry));

            if (_keptWhileReading.TryGetValue(siteId, out var kept))
                kept.Add(entry);
        }
    }

    private static SiteList With(SiteList list, SiteEntry entry) =>
        list with { Entries = [.. list.Entries.Where(known => known.Id != entry.Id), entry] };

    private void Invalidate()
    {
        lock (_gate)
            _shows = null;

        Changed?.Invoke();
    }

    private bool IsMissing(Show show, string siteId) =>
        _sites.ContainsKey(siteId) && !show.Sites.ContainsKey(siteId) &&
        LastOutcome(show, siteId) == SyncOutcome.NoMatch &&
        Expects(show, siteId) &&
        !show.Keys.Any(key => store.Pick(key, siteId) is not null);

    private bool HasUnsentStatus(Show show, string siteId)
    {
        lock (_gate)
            return UnsentStatus(show, siteId) is { } status && show.Sites.GetValueOrDefault(siteId)?.Status != status;
    }

    private bool HasFailed(Show show, string siteId) =>
        LastSeen(show, siteId) is { } last && !HasReached(show, siteId, last) &&
        (last.Sites[siteId] == SyncOutcome.Failed || (last.Sites[siteId] == SyncOutcome.NoMatch && show.Sites.ContainsKey(siteId) && _sites.GetValueOrDefault(siteId)?.AnimeOnly == false));

    private bool IsQuiet(Show show, string siteId) =>
        IsMissing(show, siteId) ? show.Keys.Any(key => store.IsDismissed(key, siteId))
        : HasUnsentStatus(show, siteId) ? show.Keys.Any(key => _quietStatuses.Contains((siteId, key)))
        : LastSeen(show, siteId) is { } failed && show.Keys.Any(key => store.IsDismissed(key, FailureName(siteId, failed)));

    private static string FailureName(string siteId, WatchedEpisode failed) => $"{siteId}@{failed.At.UtcTicks}";

    private static bool HasReached(Show show, string siteId, WatchedEpisode episode)
    {
        if (show.Sites.GetValueOrDefault(siteId) is not { } entry)
            return false;

        if (show.Kind == MediaKind.Movie)
            return entry.Status == WatchStatus.Completed;

        var place = (episode.Season ?? 1, episode.Episode ?? 0);

        return show.IsAnime ? entry.Progress >= episode.Episode
            : entry.Next is { } next ? Place(next).CompareTo(place) > 0 : entry.LastWatched is { } last && Place(last).CompareTo(place) >= 0;
    }

    private static WatchedEpisode? LastSeen(Show show, string siteId) => show.History.FirstOrDefault(episode => episode.Sites.ContainsKey(siteId));

    private static SyncOutcome? LastOutcome(Show show, string siteId) => LastSeen(show, siteId)?.Sites[siteId];

    private string? PickFor(string pluginId, NowPlaying media)
    {
        var show = TitleKey.Of(media.Title, media.Season);

        return store.Pick(show, pluginId) ?? store.Pick(show with { Season = TitleKey.WholeSeries }, pluginId);
    }

    private sealed class PluginWatchlist(WatchlistService service, string pluginId) : IWatchlist
    {
        public IDisposable Register(IWatchSite site)
        {
            service.Register(pluginId, site);
            return new Registration(() => service.Remove(pluginId, site));
        }

        public void Report(SyncReport report) => service.Report(pluginId, report);

        public string? PickFor(NowPlaying media) => service.PickFor(pluginId, media);
    }

    private sealed class Registration(Action remove) : IDisposable
    {
        public void Dispose() => remove();
    }
}
