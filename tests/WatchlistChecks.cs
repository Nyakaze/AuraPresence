#:property TargetFramework=net10.0-windows10.0.19041.0
#:property UseWPF=true
#:property PublishAot=false
#:project ../src/Aura.Presence.App/Aura.Presence.App.csproj

using System.IO;
using Aura.Presence.App;
using Aura.Presence.App.Arbitration;
using Aura.Presence.App.Plugins;
using Aura.Presence.App.Watchlist;
using Aura.Presence.Sdk;

await HostTellsTheWatchlist();
Console.WriteLine("All watchlist checks passed.");

static async Task HostTellsTheWatchlist()
{
    var settingsFile = Path.Combine(Path.GetTempPath(), $"aura-watchlist-checks-{Guid.NewGuid():N}.json");
    var service = new WatchlistService();
    var host = new PluginHost(new ActivityArbiter(), new JsonSettings(settingsFile), service);
    await host.StartAsync([new SitePlugin()]);
    var loaded = host.Plugins[0];

    Check(service.Sites.ContainsKey("check-site"), "a started plugin's site is known");
    await host.SetEnabledAsync(loaded, false);
    Check(service.Sites.Count == 0, "turning a plugin off removes its site");
    await host.SetEnabledAsync(loaded, true);
    Check(service.Sites.Count == 1, "turning it on registers it once");

    await host.DisposeAsync();
    File.Delete(settingsFile);
    Directory.Delete(AppPaths.PluginDataFor("check-site"), recursive: true);
}

static void Check(bool condition, string what)
{
    if (condition)
        return;

    Console.Error.WriteLine($"FAILED: {what}");
    Environment.Exit(1);
}

sealed class SitePlugin : IPresencePlugin
{
    public string Id => "check-site";

    public string DisplayName => Id;

    public Task StartAsync(IPluginContext context, CancellationToken cancellationToken)
    {
        context.Watchlist.Register(new FakeSite());
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

sealed class FakeSite(string name = "Check Site", bool animeOnly = false, int percent = 80) : IWatchSite
{
    public List<(SiteEntry Entry, SiteChange Change)> Saved { get; } = [];

    public List<SiteEntry> Entries { get; set; } = [];

    public Exception? Error { get; set; }

    public SiteEntry? Found { get; set; }

    public string Name => name;

    public bool AnimeOnly => animeOnly;

    public int WatchedPercent => percent;

    public int Reads { get; private set; }

    public Task<IReadOnlyList<SiteEntry>> ReadAsync(CancellationToken cancellationToken)
    {
        Reads++;
        return Error is null ? Task.FromResult<IReadOnlyList<SiteEntry>>([.. Entries]) : Task.FromException<IReadOnlyList<SiteEntry>>(Error);
    }

    public Task<IReadOnlyList<SiteEntry>> SearchAsync(string text, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<SiteEntry>>([.. Entries.Where(entry => entry.Title.Contains(text, StringComparison.OrdinalIgnoreCase))]);

    public Task<SiteEntry?> FindAsync(NowPlaying media, CancellationToken cancellationToken) => Task.FromResult(Found);

    public Task<SiteEntry> SaveAsync(SiteEntry entry, SiteChange change, CancellationToken cancellationToken)
    {
        if (Error is not null)
            return Task.FromException<SiteEntry>(Error);

        Saved.Add((entry, change));
        return Task.FromResult(entry with { Status = change.Status ?? entry.Status, Progress = change.Progress ?? entry.Progress });
    }
}
