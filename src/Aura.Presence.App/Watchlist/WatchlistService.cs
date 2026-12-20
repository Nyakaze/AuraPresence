using System.Collections.Immutable;
using Aura.Presence.Sdk;

namespace Aura.Presence.App.Watchlist;

public sealed class WatchlistService(TimeProvider? time = null)
{
    private readonly AppLog _log = AppLog.For("Watchlist");
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private ImmutableDictionary<string, IWatchSite> _sites = ImmutableDictionary<string, IWatchSite>.Empty;

    public event Action? Changed;

    public IReadOnlyDictionary<string, IWatchSite> Sites => _sites;

    public IWatchlist For(string pluginId) => new PluginWatchlist(this, pluginId);

    public void Remove(string pluginId)
    {
        if (ImmutableInterlocked.TryRemove(ref _sites, pluginId, out _))
            Changed?.Invoke();
    }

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

    private void Report(string pluginId, SyncReport report) =>
        _log.Info($"{pluginId} reported {report.Outcome} for '{report.Media.Title}' season {report.Media.Season} episode {report.Media.Episode} at {_time.GetLocalNow():HH:mm:ss}.");

    private sealed class PluginWatchlist(WatchlistService service, string pluginId) : IWatchlist
    {
        public IDisposable Register(IWatchSite site)
        {
            service.Register(pluginId, site);
            return new Registration(() => service.Remove(pluginId, site));
        }

        public void Report(SyncReport report) => service.Report(pluginId, report);

        public string? PickFor(NowPlaying media) => null;
    }

    private sealed class Registration(Action remove) : IDisposable
    {
        public void Dispose() => remove();
    }
}
