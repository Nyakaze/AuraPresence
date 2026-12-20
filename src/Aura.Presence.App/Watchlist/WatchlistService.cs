using System.Collections.Immutable;
using Aura.Presence.Sdk;

namespace Aura.Presence.App.Watchlist;

public sealed class WatchlistService(WatchStore store, TimeProvider? time = null)
{
    private const int DefaultPercent = 80;

    private readonly AppLog _log = AppLog.For("Watchlist");
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, (TitleKey Show, int? Episode, int Ids)> _counted = [];
    private ImmutableDictionary<string, IWatchSite> _sites = ImmutableDictionary<string, IWatchSite>.Empty;

    public event Action? Changed;

    public IReadOnlyDictionary<string, IWatchSite> Sites => _sites;

    public int WatchedPercent => _sites.Values.Select(site => site.WatchedPercent).DefaultIfEmpty(DefaultPercent).Min();

    public IWatchlist For(string pluginId) => new PluginWatchlist(this, pluginId);

    public void Remove(string pluginId)
    {
        if (ImmutableInterlocked.TryRemove(ref _sites, pluginId, out _))
            Changed?.Invoke();
    }

    public ValueTask SeeAsync(MediaUpdate update)
    {
        if (update.Media is not { Season: not 0 } media || media is not ({ Kind: MediaKind.Movie } or { Kind: MediaKind.Episode, Episode: not null }))
        {
            lock (_gate)
                _counted.Remove(update.SourceId);

            return ValueTask.CompletedTask;
        }

        if (media is not { Position: { } position, Duration: { } duration } || duration <= TimeSpan.Zero || position / duration * 100 < WatchedPercent)
            return ValueTask.CompletedTask;

        var counted = (TitleKey.Of(media.Title, media.Season), media.Episode, media.Ids.Count);

        lock (_gate)
        {
            if (_counted.TryGetValue(update.SourceId, out var last) && last == counted)
                return ValueTask.CompletedTask;

            _counted[update.SourceId] = counted;
        }

        store.Add(Watched(media, update.SourceId));
        Changed?.Invoke();

        return ValueTask.CompletedTask;
    }

    private WatchedEpisode Watched(NowPlaying media, string source) =>
        new(media.Title, media.Season, media.Kind == MediaKind.Movie ? null : media.Episode, media.EpisodeTitle, media.Kind, media.IsAnime, media.Ids,
            media.PosterUrl, source, _time.GetUtcNow());

    private void Register(string pluginId, IWatchSite site)
    {
        ImmutableInterlocked.AddOrUpdate(ref _sites, pluginId, site, (_, _) => site);
        Changed?.Invoke();
    }

    private void Remove(string pluginId, IWatchSite site)
    {
        if (_sites.TryGetValue(pluginId, out var current) && current == site)
            Remove(pluginId);
    }

    private void Report(string pluginId, SyncReport report)
    {
        var media = report.Entry is { } entry ? report.Media with { Ids = entry.Ids.Concat(report.Media.Ids).DistinctBy(id => id.Key).ToDictionary() } : report.Media;
        store.SetOutcome(store.Add(Watched(media, "")), pluginId, report.Outcome);
        _log.Info($"'{media.Title}' season {media.Season?.ToString() ?? "-"} episode {media.Episode?.ToString() ?? "-"} on {pluginId}: {report.Outcome}" +
                  $"{(report.Message is null ? "" : $" ({report.Message})")}.");
        Changed?.Invoke();
    }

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
