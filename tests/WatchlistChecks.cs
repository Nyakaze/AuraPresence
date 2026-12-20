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
TitlesCompare();
HistorySurvives();
await PlaybackCounts();
Directory.Delete(Folders.Root, recursive: true);
Console.WriteLine("All watchlist checks passed.");

static async Task HostTellsTheWatchlist()
{
    var settingsFile = Path.Combine(Path.GetTempPath(), $"aura-watchlist-checks-{Guid.NewGuid():N}.json");
    var service = new WatchlistService(new WatchStore(NewFolder()));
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

static void TitlesCompare()
{
    Check(TitleKey.Of("Reincarnated as a Sword Season 2", null) == TitleKey.Of("Reincarnated as a Sword", 2), "a season in the title counts");
    Check(TitleKey.Of("Reincarnated as a Sword Season 2", 2) == TitleKey.Of("Reincarnated as a Sword", 2), "a season given twice counts once");
    Check(TitleKey.Of("Frieren 2nd Season", 2) == TitleKey.Of("Frieren", 2), "an ordinal season is understood");
    Check(TitleKey.Of("Pokémon", null) == TitleKey.Of("POKEMON", 1), "accents and case are ignored");
    Check(TitleKey.Of("Frieren", 1) != TitleKey.Of("Frieren", 2), "seasons differ");
    Check(TitleKey.Of("Season 2", null).Title.Length > 0 && TitleKey.Of("!!", null).Title.Length > 0, "a title never becomes empty");
}

static void HistorySurvives()
{
    var folder = NewFolder();
    var store = new WatchStore(folder);
    var now = new DateTimeOffset(2026, 12, 20, 15, 0, 0, TimeSpan.Zero);
    var key = TitleKey.Of("Sword", 2);
    var first = store.Add(Watched("Sword", 2, 9, now));
    store.Add(Watched("Sword Season 2", 2, 9, now.AddHours(11)));
    Check(store.History.Count == 1, "the same episode within 12 hours is one entry");
    store.SetOutcome(first, "check-site", SyncOutcome.Synced);
    Check(new WatchStore(folder).History.Single().Sites["check-site"] == SyncOutcome.Synced, "the history survives a restart");
    new WatchStore(folder).Add(Watched("Sword", 2, 9, now.AddMinutes(5)));
    Check(new WatchStore(folder).History.Count == 1, "finishing it again after a restart adds nothing");
    store.Add(Watched("Sword", 2, 9, now.AddHours(13)));
    Check(store.History.Count == 2 && store.History[0].At > store.History[1].At, "watching it again later is a new entry, newest first");
    store.SetPick(key, "check-site", "42");
    store.Dismiss(key, "other-site");
    store.SetList("check-site", new SiteList(now, [Entry("42", "Sword II", 9)]));
    var reopened = new WatchStore(folder);
    Check(reopened.Pick(key, "check-site") == "42", "a pick survives a restart");
    Check(reopened.IsDismissed(key, "other-site") && !reopened.IsDismissed(key, "check-site"), "a dismissed notice survives a restart");
    Check(reopened.Lists["check-site"].Entries.Single() is { Id: "42", Progress: 9 }, "the last list survives a restart");
    reopened.SetPick(key, "check-site", null);
    Check(new WatchStore(folder).Pick(key, "check-site") is null, "a pick can be taken back");

    var file = Path.Combine(folder, "watchlist.json");
    var brokenFile = file + ".broken";
    File.WriteAllText(file, "{\"History\": [{");
    var damaged = new WatchStore(folder);
    Check(damaged.History.Count == 0 && File.Exists(brokenFile), "a damaged file is kept aside");
    damaged.Add(Watched("Sword", 2, 10, now));
    Check(new WatchStore(folder).History.Count == 1, "and a new one starts");

    var before = File.ReadAllText(file);
    using (File.Open(file, FileMode.Open, FileAccess.Read, FileShare.None))
        damaged = new WatchStore(folder);

    damaged.Add(Watched("Sword", 2, 11, now));
    Check(File.ReadAllText(file) == before, "a file that couldn't be read is never overwritten");
}

static async Task PlaybackCounts()
{
    var time = new FakeTime();
    var store = new WatchStore(NewFolder());
    var service = new WatchlistService(store, time: time);
    var media = new NowPlaying { Title = "Sword", Kind = MediaKind.Episode, Season = 2, Episode = 9, Duration = TimeSpan.FromMinutes(100) };
    ValueTask At(int minute, NowPlaying? other = null) => service.SeeAsync(new MediaUpdate("check-video", (other ?? media) with { Position = TimeSpan.FromMinutes(minute) }, time.GetUtcNow()));

    await At(79);
    Check(store.History.Count == 0, "79 % of an episode doesn't count");
    await At(80);
    Check(store.History.Count == 1 && store.History[0].Source == "check-video", "80 % counts without a site");
    time.Advance(TimeSpan.FromHours(13));
    await At(81);
    Check(store.History.Count == 1, "an episode left paused overnight counts once");
    await At(95, media with { Season = 0, Episode = 1 });
    await At(95, media with { Episode = null });
    await At(95, media with { Kind = MediaKind.Track });
    Check(store.History.Count == 1, "specials, unknown episodes and music don't count");

    var site = service.For("check-site");
    site.Register(new FakeSite(percent: 60));
    await At(60, media with { Episode = 10 });
    Check(store.History.Count == 2, "a site that marks at 60 % lowers the watched point to 60 %");

    site.Report(new SyncReport(media with { Episode = 11 }, SyncOutcome.Synced));
    await At(60, media with { Episode = 11, Ids = new Dictionary<string, string> { [MediaIdKeys.Imdb] = "tt1" } });
    Check(store.History.Count == 3 && store.History[0].Sites["check-site"] == SyncOutcome.Synced, "a report that comes before the episode creates it once");
    Check(store.History[0].Ids.ContainsKey(MediaIdKeys.Imdb), "ids that arrive later are kept");

    site.Report(new SyncReport(media with { Episode = 11 }, SyncOutcome.Synced, Entry("42", "Sword II", 11) with { Ids = new Dictionary<string, string> { [MediaIdKeys.AniList] = "42" } }));
    Check(store.History[0].Ids[MediaIdKeys.AniList] == "42", "the site's answer names the show");

    Check(site.PickFor(media) is null, "no pick, no answer");
    store.SetPick(TitleKey.Of("Sword", 2), "check-site", "42");
    Check(site.PickFor(media) == "42" && site.PickFor(media with { Season = 1 }) is null, "a plugin gets the picked match for its season");
}

static WatchedEpisode Watched(string title, int? season, int? episode, DateTimeOffset at) =>
    new(title, season, episode, null, MediaKind.Episode, false, new Dictionary<string, string>(), null, "check-video", at);

static SiteEntry Entry(string id, string title, int progress) =>
    new() { Id = id, Title = title, Url = new Uri($"https://example.com/{id}"), Status = WatchStatus.Watching, Progress = progress };

static string NewFolder() => Directory.CreateDirectory(Path.Combine(Folders.Root, Guid.NewGuid().ToString("N"))).FullName;

static void Check(bool condition, string what)
{
    if (condition)
        return;

    Console.Error.WriteLine($"FAILED: {what}");
    Environment.Exit(1);
}

static class Folders
{
    public static string Root { get; } = Directory.CreateTempSubdirectory("aura-watchlist-checks-").FullName;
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

sealed class FakeTime : TimeProvider
{
    private readonly List<FakeTimer> _timers = [];
    private DateTimeOffset _now = new(2026, 12, 20, 15, 0, 0, TimeSpan.Zero);

    public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;

    public override DateTimeOffset GetUtcNow() => _now;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new FakeTimer(this, () => callback(state));
        timer.Change(dueTime, period);
        _timers.Add(timer);
        return timer;
    }

    public void Advance(TimeSpan by)
    {
        _now += by;

        foreach (var timer in _timers.ToArray())
            timer.FireIfDue();
    }

    private sealed class FakeTimer(FakeTime time, Action fire) : ITimer
    {
        private DateTimeOffset? _due;

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            _due = dueTime == Timeout.InfiniteTimeSpan ? null : time._now + dueTime;
            return true;
        }

        public void FireIfDue()
        {
            if (_due is not { } due || due > time._now)
                return;

            _due = null;
            fire();
        }

        public void Dispose() => _due = null;

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
