#:property TargetFramework=net10.0-windows10.0.19041.0
#:property UseWPF=true
#:property PublishAot=false
#:project ../src/Aura.Presence.App/Aura.Presence.App.csproj

using System.IO;
using System.Net.Http;
using Aura.Presence.App;
using Aura.Presence.App.Arbitration;
using Aura.Presence.App.Plugins;
using Aura.Presence.App.Ui;
using Aura.Presence.App.Watchlist;
using Aura.Presence.Sdk;
using Aura.Presence.Services.AniList;
using Aura.Presence.Services.Cinemeta;

await HostTellsTheWatchlist();
TitlesCompare();
HistorySurvives();
await PlaybackCounts();
ListsBecomeShows();
await AirDatesCount();
await ListsAreRead();
await ChangesWait();
await ChangesFitEachSite();
await FailuresCanBeFixed();
await ChangesStayWithTheirShow();
await FailuresGiveNotices();
RowsAreArranged();
await ShowPageListsEpisodes();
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
    var first = store.Add([Watched("Sword", 2, 9, now)]);
    store.Add([Watched("Sword Season 2", 2, 9, now.AddHours(11))]);
    Check(store.History.Count == 1, "the same episode within 12 hours is one entry");
    store.SetOutcome(first, "check-site", SyncOutcome.Synced);
    Check(new WatchStore(folder).History.Single().Sites["check-site"] == SyncOutcome.Synced, "the history survives a restart");
    new WatchStore(folder).Add([Watched("Sword", 2, 9, now.AddMinutes(5))]);
    Check(new WatchStore(folder).History.Count == 1, "finishing it again after a restart adds nothing");
    store.Add([Watched("Sword", 2, 9, now.AddHours(13))]);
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
    damaged.Add([Watched("Sword", 2, 10, now)]);
    Check(new WatchStore(folder).History.Count == 1, "and a new one starts");

    var before = File.ReadAllText(file);
    using (File.Open(file, FileMode.Open, FileAccess.Read, FileShare.None))
        damaged = new WatchStore(folder);

    damaged.Add([Watched("Sword", 2, 11, now)]);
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

static void ListsBecomeShows()
{
    var now = new DateTimeOffset(2026, 12, 20, 15, 0, 0, TimeSpan.Zero);
    SiteEntry Anime(string id, string title, int progress, params (string, string)[] ids) =>
        Entry(id, title, progress) with { IsAnime = true, Ids = ids.ToDictionary(), ChangedAt = now };
    IReadOnlyList<Show> Merge(Dictionary<string, SiteEntry[]> lists, IReadOnlyList<WatchedEpisode>? history = null, Func<TitleKey, string, string?>? pick = null) =>
        ShowMerger.Merge(lists.ToDictionary(list => list.Key, list => new SiteList(now, list.Value)), history ?? [], pick ?? ((_, _) => null));

    var merged = Merge(new()
    {
        ["a"] = [Anime("1", "Sousou no Frieren", 9, ("anilist", "1"), ("mal", "11"))],
        ["b"] = [Anime("11", "Frieren", 7, ("mal", "11")) with { Status = WatchStatus.Paused, ChangedAt = now.AddDays(1) }],
        ["c"] = [Anime("5", "Frieren: Beyond", 8, ("simkl", "5"), ("anilist", "1"))]
    });
    Check(merged.Count == 1 && merged[0].Sites.Count == 3, "three sites with shared ids are one show");
    Check(merged[0].Progress == 9 && merged[0].Status == WatchStatus.Paused, "highest progress, newest status");
    Check(merged.Single().Sites["b"].Progress == 7, "each site keeps its own state");

    merged = Merge(new()
    {
        ["a"] = [Anime("1", "Sword", 12, ("anilist", "1"), ("imdb", "tt1"))],
        ["c"] = [Anime("6", "Sword Season 2", 3, ("simkl", "6"), ("anilist", "2"), ("imdb", "tt1"))]
    });
    Check(merged.Count == 2, "two seasons with the same IMDb id stay two shows");

    merged = Merge(new()
    {
        ["a"] = [Anime("1", "Tensei Shitara Ken Deshita 2nd Season", 3, ("anilist", "1")) with { OtherTitles = ["Sword Season 2"] }],
        ["b"] = [Anime("11", "Sword 2nd Season", 2, ("mal", "11"))]
    });
    Check(merged.Count == 1, "two sites without shared ids join by title and season");

    merged = Merge(new()
    {
        ["a"] = [Anime("1", "Sword", 3, ("anilist", "1"))],
        ["b"] = [Anime("11", "Sword", 2, ("mal", "11")), Anime("12", "Sword", 0, ("mal", "12"))]
    });
    Check(merged.Count == 3, "two candidates on one site join nothing");

    merged = Merge(new()
    {
        ["a"] = [Anime("1", "Sword", 3, ("anilist", "1"), ("mal", "99"))],
        ["b"] = [Anime("11", "Sword", 2, ("mal", "11"))]
    });
    Check(merged.Count == 2, "the same title with different ids stays apart");

    merged = Merge(new()
    {
        ["b"] = [Anime("11", "Sword", 2, ("mal", "11"))],
        ["a"] = [Anime("1", "Blade", 3, ("anilist", "1"))],
        ["c"] = [Anime("5", "Saber", 8, ("mal", "11"), ("anilist", "1"))]
    });
    Check(merged.Count == 1, "a site that knows both ids joins the other two");

    var dexter = Entry("9", "Dexter: Resurrection", 11) with { Ids = new Dictionary<string, string> { ["imdb"] = "tt9" }, Next = new EpisodeRef(2, 2) };
    var episode = Watched("Dexter Resurrection", 1, 10, now);
    merged = Merge(new() { ["c"] = [dexter] }, [episode with { Season = 2, Episode = 1, At = now.AddDays(1) }, episode, Watched("Other name", 2, 2, now) with { Ids = dexter.Ids }]);
    Check(merged.Count == 1 && merged.Single().History.Count == 3, "two seasons of a TV show are one row");
    Check(merged.Single().History[0].Season == 2 && merged.Single().Next == new EpisodeRef(2, 2), "the history is newest first and the next episode comes from the site");

    merged = Merge([], [episode with { Season = 2, Episode = 1, At = now.AddDays(1) }, episode]);
    Check(merged.Single() is { Status: WatchStatus.Watching, Progress: 2, LastWatched: { Season: 2, Number: 1 } }, "a show known only from the history is one row too");

    var sword = Watched("Reincarnated as a Sword", 2, 9, now);
    merged = Merge(new() { ["a"] = [Anime("1", "Reincarnated as a Sword", 12, ("anilist", "1")), Anime("2", "Reincarnated as a Sword Season 2", 8, ("anilist", "2"))] }, [sword]);
    Check(merged.Single(show => show.Sites["a"].Id == "2").History.Count == 1, "an anime episode joins its season");

    merged = Merge(new() { ["a"] = [Anime("1", "Sword", 9, ("anilist", "1"))], ["b"] = [Anime("11", "Ken", 7, ("mal", "11"))] }, null,
        (show, site) => site == "b" && show == TitleKey.Of("Sword", 1) ? "11" : null);
    Check(merged.Single().Sites.ContainsKey("b"), "a picked entry joins despite its title");

    merged = Merge(new() { ["a"] = [Anime("1", "Sword", 9, ("anilist", "1"), ("mal", "12"))], ["b"] = [Anime("11", "Ken", 7, ("mal", "11")), Anime("12", "Sword", 1, ("mal", "12"))] }, null,
        (show, site) => site == "b" && show == TitleKey.Of("Sword", 1) ? "11" : null);
    Check(merged.Count == 2 && merged.Single(show => show.Sites.Count == 2).Sites["b"].Id == "11", "a pick replaces the entry that was joined");

    merged = Merge([], [new("Heat", null, null, null, MediaKind.Movie, false, new Dictionary<string, string>(), null, "check-video", now)]);
    Check(merged.Single() is { Status: WatchStatus.Completed, Kind: MediaKind.Movie }, "a watched movie without a site is completed");

    merged = Merge(new() { ["c"] = [Entry("1", "Fargo", 3)] }, [new("Fargo", null, null, null, MediaKind.Movie, false, new Dictionary<string, string>(), null, "check-video", now)]);
    Check(merged.Count == 2, "a movie and a TV show with one name stay apart");

    merged = Merge(new() { ["a"] = [Anime("1", "Sword", 9, ("anilist", "1")) with { Episodes = 12 }, Anime("2", "Bow", 12, ("anilist", "2")) with { Episodes = 12 }] });
    Check(merged[0].Next == new EpisodeRef(null, 10) && merged[0].LastWatched == new EpisodeRef(null, 9) && merged[1].Next is null, "an anime continues after its last episode");
}

static async Task AirDatesCount()
{
    var time = new FakeTime();
    var web = new FakeWeb
    {
        ["graphql"] = """
            {"data":{"Page":{"media":[
              {"id":1,"idMal":11,"status":"RELEASING","episodes":25,"season":"FALL","seasonYear":2026,"nextAiringEpisode":{"episode":12,"airingAt":1798300800}},
              {"id":2,"idMal":12,"status":"FINISHED","episodes":12,"nextAiringEpisode":null},
              {"id":3,"idMal":null,"status":"RELEASING","episodes":null,"nextAiringEpisode":null}]}}}
            """,
        ["tt9.json"] = $$$"""{"meta":{"videos":[{{{string.Join(',', Videos())}}}]}}"""
    };
    var air = new AirDates(new AniListClient(new HttpClient(web)), new CinemetaClient(new HttpClient(web)), time);
    var airing = Show("1", 10, 25, ("anilist", "1"));
    var byMal = Show("2", 12, 12, ("mal", "12"));
    var unknown = Show("3", 11, null, ("anilist", "3"));
    var dexter = Merged(Entry("9", "Dexter", 11) with { Ids = new Dictionary<string, string> { ["imdb"] = "tt9" }, LastWatched = new(2, 1), Next = new(2, 2) });
    Check(air.For(airing) is null && ShowProgress.Of(dexter, null) is { At: 11, Total: null, Left: 0 }, "without air dates the site's count is used");

    await air.LoadAsync([airing, byMal, unknown, dexter], CancellationToken.None);
    var progress = ShowProgress.Of(dexter, air.For(dexter));
    Check(progress is { Season: 2, At: 1, Total: 10, Aired: 7, Left: 6 }, "a TV show counts its current season");
    Check(air.For(dexter)!.Next == new EpisodeRef(2, 8), "a TV show's next air date is its first episode still to come");
    progress = ShowProgress.Of(airing, air.For(airing));
    Check(progress is { At: 10, Total: 25, Aired: 11, Left: 1 } && air.For(airing)!.Next == new EpisodeRef(null, 12), "an airing anime counts what is out");
    Check(air.For(airing)!.Season == new AnimeSeason("FALL", 2026) && air.For(byMal)!.Season is null, "an anime's season is known");
    progress = ShowProgress.Of(unknown, air.For(unknown));
    Check(progress is { At: 11, Total: null, Left: 0 } && progress.NextToWatch == new EpisodeRef(null, 12), "an unknown total works");
    Check(ShowProgress.Of(byMal, air.For(byMal)) is { Aired: 12, Left: 0, NextToWatch: null }, "a finished anime found by its MyAnimeList id");

    var behind = Merged(Entry("9", "Dexter", 10) with { Ids = dexter.Ids, LastWatched = new(1, 9) });
    Check(ShowProgress.Of(behind, air.For(behind)) is { Season: 1, At: 9, Left: 8, NextToWatch: { Season: 1, Number: 10 } }, "what's left spans seasons");
    var caughtUp = Merged(Entry("9", "Dexter", 17) with { Ids = dexter.Ids, LastWatched = new(2, 7) });
    Check(ShowProgress.Of(caughtUp, air.For(caughtUp)) is { Season: 2, At: 7, Left: 0, NextToWatch: { Number: 8 } }, "an up to date show waits for the next episode");

    var requests = web.Requests;
    await air.LoadAsync([airing, dexter], CancellationToken.None);
    Check(web.Requests == requests, "a second load within 6 hours asks nothing");
    time.Advance(TimeSpan.FromDays(7));
    Check(air.For(airing) is { Aired: 12, Next: null } && air.For(dexter)!.Aired == 18, "an episode counts as aired once its time passes");
    web.Clear();
    await air.LoadAsync([airing, dexter], CancellationToken.None);
    Check(web.Requests > requests && air.For(airing) is not null && air.For(dexter) is not null, "a failed lookup keeps the old answer");

    var now = new DateTimeOffset(new DateTime(2026, 12, 20, 15, 0, 0));
    Check(WhenText.Of(now.AddHours(1), now) == "today", "today");
    Check(WhenText.Of(now.AddDays(1), now) == "tomorrow", "tomorrow");
    Check(WhenText.Of(now.AddDays(2), now) == "on Tuesday", "a weekday within six days");
    Check(WhenText.Of(now.AddDays(7), now) == "on December 27", "the same weekday next week is a date");
    Check(WhenText.Of(now.AddDays(15), now) == "on January 4", "a date after that");
    Check(WhenText.Of(now.AddDays(201), now) == "on Jul 9, 2027", "a far date in another year says which");
    Check(AnimeSeason.Of(now) == new AnimeSeason("FALL", 2026) && AnimeSeason.Of(now.AddDays(15)) == new AnimeSeason("WINTER", 2027), "a season is a quarter of the year");

    static Show Merged(SiteEntry entry) =>
        ShowMerger.Merge(new Dictionary<string, SiteList> { ["a"] = new(DateTimeOffset.UnixEpoch, [entry]) }, [], (_, _) => null).Single();
    static Show Show(string id, int at, int? total, (string, string) ids) =>
        Merged(Entry(id, "Anime " + id, at) with { IsAnime = true, Episodes = total, Ids = new[] { ids }.ToDictionary() });
    static IEnumerable<string> Videos()
    {
        yield return """{"season":0,"episode":1,"name":"Special","released":"2025-01-01T00:00:00.000Z"}""";

        for (var number = 1; number <= 10; number++)
        {
            yield return $$"""{"season":1,"number":{{number}},"name":"One {{number}}","released":"2025-02-{{number:00}}T00:00:00.000Z"}""";
            yield return $$"""{"season":2,"episode":{{number}},"name":"Two {{number}}","released":"{{new DateTime(2026, 12, 19).AddDays((number - 7) * 7):yyyy-MM-dd}}T04:00:00.000Z"}""";
        }
    }
}

static async Task ListsAreRead()
{
    var time = new FakeTime();
    var folder = NewFolder();
    var store = new WatchStore(folder);
    store.SetList("a", new SiteList(time.GetUtcNow().AddHours(-1), [Entry("1", "Sword", 8) with { IsAnime = true }, Entry("2", "Bow", 3) with { IsAnime = true }]));
    var service = new WatchlistService(store, time: time);
    Check(service.Shows.Count == 0, "a site that isn't there any more shows nothing");
    var first = new FakeSite("First", animeOnly: true) { Entries = [Entry("1", "Sword", 9) with { IsAnime = true }, Entry("2", "Bow", 3) with { IsAnime = true }] };
    var second = new FakeSite("Second", animeOnly: true) { Entries = [Entry("22", "Bow", 4) with { IsAnime = true }] };
    service.For("a").Register(first);
    service.For("b").Register(second);
    Check(service.Shows.Count == 2, "the saved lists show before anything is read");

    var changes = 0;
    service.Changed += () => changes++;
    await Task.WhenAll(service.RefreshAsync(), service.RefreshAsync());
    Check(first.Reads == 1, "two refreshes at once read once");
    Check(changes > 0 && service.Shows.Single(show => show.Title == "Sword").Progress == 9, "the new list shows");
    time.Advance(TimeSpan.FromMinutes(4));
    await service.RefreshAsync();
    Check(first.Reads == 1 && service.ReadAt == time.GetUtcNow().AddMinutes(-4), "a refresh within 5 minutes reads nothing");
    first.Error = new HttpRequestException("offline");
    time.Advance(TimeSpan.FromMinutes(2));
    await service.RefreshAsync();
    Check(service.Shows.Count == 2 && second.Reads == 2, "a site that fails keeps its last list");
    Check(service.ReadAt == time.GetUtcNow().AddMinutes(-6), "and the page says how old that is");
    first.Error = null;
    service.For("a").Register(first);
    await service.RefreshAsync();
    Check(first.Reads == 3, "a site that signs in again is read again");
    Check(first.Saved.Count + second.Saved.Count == 0, "reading never writes");
    first.WhileReading = () => service.For("a").Report(new SyncReport(new NowPlaying { Title = "Bow", Season = 1, Episode = 5, Kind = MediaKind.Episode }, SyncOutcome.Synced, Entry("2", "Bow", 5) with { IsAnime = true }));
    await service.RefreshAsync(force: true);
    Check(service.Shows.Single(show => show.Title == "Bow").Progress == 5 && !service.Reading, "an episode synced while the list is read isn't lost");

    var media = new NowPlaying { Title = "Sword", Kind = MediaKind.Episode, Season = 1, Episode = 10 };
    service.For("a").Report(new SyncReport(media, SyncOutcome.Synced, Entry("1", "Sword", 10) with { IsAnime = true }));
    Check(service.Shows.Single(show => show.Title == "Sword").Progress == 10, "a synced episode shows without reading again");
    service.For("b").Report(new SyncReport(media, SyncOutcome.NoMatch));
    Check(service.Notices.Single() is { SiteId: "b", Episode: 10 }, "an anime one site doesn't know gives a notice");
    var sword = service.Shows.Single(show => show.Title == "Sword");
    Check(service.NeedsAttention(sword, "b") && !service.NeedsAttention(sword, "a"), "that site is marked");
    service.Dismiss(service.Notices.Single());
    Check(service.Notices.Count == 0 && service.NeedsAttention(sword, "b"), "a dismissed notice stays away, the mark stays");
    Check(new WatchlistService(new WatchStore(folder)).Notices.Count == 0, "also after a restart");

    service.For("b").Report(new SyncReport(media with { Title = "Shadowhunters" }, SyncOutcome.NoMatch));
    Check(service.Notices.Count == 0, "a TV show no anime site knows gives none");

    var playing = media with { Title = "Heat", Kind = MediaKind.Movie, Season = null, Episode = null, Position = TimeSpan.FromMinutes(1), Duration = TimeSpan.FromMinutes(100) };
    await service.SeeAsync(new MediaUpdate("check-video", playing, time.GetUtcNow()));
    Check(service.Playing is { Media.Title: "Heat", SourceId: "check-video" }, "what plays now is known");
    await service.SeeAsync(new MediaUpdate("check-music", playing with { Kind = MediaKind.Track }, time.GetUtcNow()));
    Check(service.Playing?.SourceId == "check-video", "music doesn't replace it");
    await service.SeeAsync(new MediaUpdate("check-video", null, time.GetUtcNow()));
    Check(service.Playing is null, "nothing plays once the player stops");
}

static SiteEntry AnimeEntry(string id, string title, int progress, int? episodes = 12) =>
    Entry(id, title, progress) with { IsAnime = true, Episodes = episodes };

static (WatchlistService Service, FakeTime Time, WatchStore Store) Service(params (string Id, FakeSite Site)[] sites)
{
    var time = new FakeTime();
    var store = new WatchStore(NewFolder());
    var service = new WatchlistService(store, time: time);

    foreach (var (id, site) in sites)
    {
        service.For(id).Register(site);
        store.SetList(id, new SiteList(time.GetUtcNow(), [.. site.Entries]));
    }

    return (service, time, store);
}

static async Task ChangesWait()
{
    var site = new FakeSite { Entries = [AnimeEntry("1", "Sword", 9), AnimeEntry("2", "Bow", 3)] };
    var (service, time, store) = Service(("a", site));
    Show Sword() => service.Shows.Single(show => show.Title == "Sword");

    service.MarkWatched(Sword(), new EpisodeRef(null, 10));
    Check(site.Saved.Count == 0 && Sword().Progress == 10 && Sword().Next?.Number == 11, "a change shows at once and isn't sent yet");
    Check(service.Pending is { Text: "Episode 10 marked on Check Site" }, "the message says what was done");
    service.Undo();
    await service.FlushAsync();
    Check(site.Saved.Count == 0 && Sword().Progress == 9 && store.History.Count == 0, "undo sends nothing and restores the show");

    service.MarkWatched(Sword(), new EpisodeRef(null, 10));
    time.Advance(TimeSpan.FromSeconds(5));
    Check(service.Pending is not null, "it can be undone for 6 seconds");
    time.Advance(TimeSpan.FromSeconds(1));
    Check(service.Pending is null, "then no longer");
    await service.FlushAsync();
    Check(site.Saved.Single().Change is { Progress: 10, Status: null }, "it is sent after 6 seconds");
    Check(store.History.Single() is { Episode: 10, Source: WatchlistService.ByHand, Sites: var sites } && sites["a"] == SyncOutcome.Synced, "the history says it was marked by hand");

    service.MarkWatched(Sword(), new EpisodeRef(null, 11));
    service.SetStatus(service.Shows.Single(show => show.Title == "Bow"), WatchStatus.Paused);
    Check(Sword().Progress == 11, "both changes show");
    await service.FlushAsync();
    Check(site.Saved.Count == 3 && site.Saved[1].Change.Progress == 11 && site.Saved[2].Change is { Status: WatchStatus.Paused, Progress: null }, "the next change sends the waiting one first");

    service.MarkWatched(Sword(), new EpisodeRef(null, 12));
    await service.FlushAsync();
    Check(site.Saved[^1].Change.Status == WatchStatus.Completed, "the last episode completes a finished show");

    site.Answer = (entry, _) => entry with { Status = WatchStatus.Watching };
    service.SetStatus(service.Shows.Single(show => show.Title == "Bow"), WatchStatus.Completed);
    Check(service.Shows.Single(show => show.Title == "Bow") is { Status: WatchStatus.Completed, Progress: 12 }, "completed means every episode");
    await service.FlushAsync();
    Check(site.Saved[^1].Change is { Status: WatchStatus.Completed, Progress: 12 } && service.Shows.Single(show => show.Title == "Bow").Status == WatchStatus.Watching, "the site's answer wins over what was sent");
    await service.FlushAsync();
    Check(site.Saved.Count == 5, "nothing is sent twice");
}

static async Task ChangesFitEachSite()
{
    var ahead = new FakeSite(animeOnly: true) { Entries = [AnimeEntry("1", "Sword", 11)] };
    var behind = new FakeSite(animeOnly: true) { Entries = [AnimeEntry("11", "Sword", 7) with { Status = WatchStatus.Planning }] };
    var missing = new FakeSite(animeOnly: true) { Found = AnimeEntry("21", "Ken", 0) with { Status = null } };
    var unknown = new FakeSite(animeOnly: true);
    var (service, _, store) = Service(("a", ahead), ("b", behind), ("c", missing), ("d", unknown));
    service.MarkWatched(service.Shows[0] with { Progress = 9 }, new EpisodeRef(null, 10));
    await service.FlushAsync();
    Check(ahead.Saved.Count == 0, "a site that is ahead isn't moved back");
    Check(behind.Saved.Single().Change.Watched.Select(episode => episode.Number).SequenceEqual([8, 9, 10]), "a site that is behind gets what it misses");
    Check(behind.Saved.Single().Change.Status == WatchStatus.Watching, "a planned show becomes Watching");
    Check(missing.Saved.Single().Change is { Progress: 10, Status: WatchStatus.Watching }, "a site without the show gets it added");
    Check(store.History[0].Sites["d"] == SyncOutcome.NoMatch && store.History[0].Sites["a"] == SyncOutcome.AlreadyThere, "every site's result is kept");

    var tv = new FakeSite { Entries = [Entry("9", "Dexter", 11) with { LastWatched = new(2, 1), Next = new(2, 2) }] };
    var animeSite = new FakeSite(animeOnly: true) { Found = AnimeEntry("5", "Dexter", 0) };
    (service, _, store) = Service(("a", animeSite), ("c", tv));
    service.MarkWatched(service.Shows[0], new EpisodeRef(2, 3));
    Check(service.Shows[0] is { Progress: 13, LastWatched: { Season: 2, Number: 3 }, Next: null }, "a TV show moves on");
    await service.FlushAsync();
    Check(animeSite.Saved.Count == 0, "a TV show doesn't go to an anime site");
    Check(tv.Saved.Single().Change.Watched.SequenceEqual([new(2, 2), new(2, 3)]), "a TV episode is sent with its season");
    Check(store.History.Select(episode => episode.Episode).SequenceEqual([3, 2]), "each episode marked by hand is in the history");
}

static async Task FailuresCanBeFixed()
{
    var first = new FakeSite(animeOnly: true) { Entries = [AnimeEntry("1", "Sword", 9)], Error = new HttpRequestException("offline") };
    var second = new FakeSite(animeOnly: true) { Entries = [AnimeEntry("11", "Sword", 9)] };
    var (service, _, store) = Service(("a", first), ("b", second));
    service.MarkWatched(service.Shows[0], new EpisodeRef(null, 10));
    await service.FlushAsync();
    Check(second.Saved.Count == 1 && service.Shows[0].History[0].Sites["a"] == SyncOutcome.Failed, "one failing site doesn't stop the other");
    Check(service.NeedsAttention(service.Shows[0], "a") && !service.NeedsAttention(service.Shows[0], "b"), "only that site is marked");
    first.Error = null;
    await service.RetryAsync(service.Shows[0], "a");
    Check(first.Saved.Single().Change.Progress == 10 && second.Saved.Count == 1 && !service.NeedsAttention(service.Shows[0], "a"), "trying again sends it to that site only");

    first.Error = new HttpRequestException("offline");
    service.SetStatus(service.Shows[0], WatchStatus.Dropped);
    await service.FlushAsync();
    Check(service.NeedsAttention(service.Shows[0], "a") && first.Saved.Count == 1, "a status that didn't arrive is marked too");
    first.Error = null;
    await service.RetryAsync(service.Shows[0], "a");
    Check(first.Saved[^1].Change.Status == WatchStatus.Dropped && !service.NeedsAttention(service.Shows[0], "a"), "and can be sent again");

    service.MarkWatched(service.Shows[0], new EpisodeRef(null, 11));
    service.Remove("a");
    await service.FlushAsync();
    service.For("a").Register(first);
    Check(service.Shows[0].History[0].Sites["a"] == SyncOutcome.Failed && second.Saved[^1].Change.Progress == 11, "a site whose plugin was turned off counts as failed");

    var paused = new FakeSite(animeOnly: true) { Entries = [AnimeEntry("1", "Sword", 9) with { Status = WatchStatus.Paused }] };
    var late = new FakeSite(animeOnly: true) { Entries = [AnimeEntry("11", "Sword", 7) with { Status = WatchStatus.Paused }] };
    (service, _, store) = Service(("a", paused), ("b", late));
    await service.RetryAsync(service.Shows[0], "b");
    Check(late.Saved.Single().Change is { Progress: 9, Status: null } && service.Shows[0].Status == WatchStatus.Paused, "catching up leaves a paused show paused");

    var known = new FakeSite(animeOnly: true) { Entries = [AnimeEntry("1", "Sword", 9)] };
    var lost = new FakeSite(animeOnly: true);
    (service, _, store) = Service(("a", known), ("b", lost));
    var media = new NowPlaying { Title = "Sword", Kind = MediaKind.Episode, Season = 1, Episode = 9 };
    service.For("b").Report(new SyncReport(media, SyncOutcome.NoMatch));
    service.Pick(service.Notices.Single().Show, "b", AnimeEntry("42", "Ken", 0) with { Status = null });
    Check(service.Shows.Single().Sites.Count == 2 && service.Notices.Count == 0, "a picked match shows at once");
    service.Undo();
    Check(service.For("b").PickFor(media) is null && service.Notices.Count == 1, "undoing a pick brings the notice back");
    service.Pick(service.Notices.Single().Show, "b", AnimeEntry("42", "Ken", 0) with { Status = null });
    await service.FlushAsync();
    Check(service.Notices.Count == 0 && service.For("b").PickFor(media) == "42", "a pick ends the notice and is remembered");
    Check(lost.Saved.Single() is { Entry.Id: "42", Change: { Progress: 9, Status: WatchStatus.Watching } } && known.Saved.Count == 0, "the picked show catches up, the other site is left alone");
    Check(service.Shows.Single().Sites["b"].Progress == 9 && !service.NeedsAttention(service.Shows.Single(), "b"), "and is one show from then on");
}

static async Task FailuresGiveNotices()
{
    var simkl = new FakeSite("Simkl") { Entries = [Entry("1", "Lost", 5) with { LastWatched = new(1, 5), Next = new(1, 6) }, AnimeEntry("2", "Sword", 9)] };
    var (service, time, store) = Service(("s", simkl));
    NowPlaying Media(string title, int episode) => new() { Title = title, Kind = MediaKind.Episode, Season = 1, Episode = episode };
    service.For("s").Report(new SyncReport(Media("Lost", 6), SyncOutcome.Failed));
    service.For("s").Report(new SyncReport(Media("Sword", 10), SyncOutcome.Failed));
    Check(service.Notices.Count == 2 && service.Notices.All(notice => notice is { IsFailure: true, SiteId: "s" }), "every failed sync gives a notice, TV shows too");
    Check(service.Notices.Single(notice => notice.Show.Title == "Lost").Episode == 6, "it names the episode");
    var card = new NoticeCard(service.Notices, "Simkl");
    Check(card is { Title: "2 shows aren’t reaching Simkl", Button: "Try again" } && card.Text.Contains("Lost") && card.Text.Contains("Sword"), "several failures share a card");

    service.Dismiss(service.Notices.Single(notice => notice.Show.Title == "Lost"));
    Check(service.Notices.Single().Show.Title == "Sword" && service.NeedsAttention(service.Shows.Single(show => show.Title == "Lost"), "s"), "a dismissed failure stays quiet, the mark stays");
    time.Advance(TimeSpan.FromMinutes(30));
    service.For("s").Report(new SyncReport(Media("Lost", 7), SyncOutcome.Failed));
    Check(service.Notices.Count == 2, "the next failure is a new notice");
    Check(new NoticeCard([service.Notices.Single(notice => notice.Show.Title == "Lost")], "Simkl") is { Title: "Lost isn’t reaching Simkl", Text: "Episode 7 didn’t arrive." }, "one failure names its episode");

    foreach (var notice in service.Notices)
        await service.RetryAsync(notice.Show, notice.SiteId);

    Check(service.Notices.Count == 0, "trying again clears them");
    service.For("s").Report(new SyncReport(Media("Lost", 5), SyncOutcome.Failed));
    Check(service.Notices.Count == 0, "an episode the site already has isn't missing");

    simkl.Error = new HttpRequestException("offline");
    service.SetStatus(service.Shows.Single(show => show.Title == "Sword"), WatchStatus.Paused);
    await service.FlushAsync();
    Check(service.Notices.Single() is { IsFailure: true, Episode: null } && new NoticeCard(service.Notices, "Simkl").Text == "The last change didn’t arrive.", "a status that didn't arrive gives one too");
    service.Dismiss(service.Notices.Single());
    Check(service.Notices.Count == 0, "and can be put off");

    simkl.Error = null;
    service.For("s").Report(new SyncReport(Media("Nowhere", 1), SyncOutcome.NoMatch));
    Check(service.Notices.Single() is { IsFailure: false, Episode: 1 }, "a show Simkl doesn't know gives a notice as well");
}

static async Task ChangesStayWithTheirShow()
{
    string[] wrong = [];
    void Expect(bool condition, string what) => wrong = condition ? wrong : [.. wrong, what];

    var animeList = new FakeSite(animeOnly: true) { Entries = [AnimeEntry("21", "One Piece", 1100, null) with { Ids = new Dictionary<string, string> { ["anilist"] = "21" } }] };
    var imdb = new Dictionary<string, string> { ["imdb"] = "tt11737520" };
    var (service, time, store) = Service(("a", animeList), ("s", new FakeSite { Entries = [Entry("8", "One Piece", 2) with { Ids = imdb, LastWatched = new(1, 2), Next = new(1, 3) }] }));
    store.Add([Watched("One Piece", 1, 2, time.GetUtcNow()) with { Ids = imdb }]);
    var liveAction = service.Shows.Single(show => !show.IsAnime);
    Expect(service.Find(liveAction) is { IsAnime: false }, "a live action opens its own page, not the anime's");
    service.SetStatus(liveAction, WatchStatus.Dropped);
    Expect(service.Shows.Single(show => show.IsAnime).Status == WatchStatus.Watching && service.Shows.Single(show => !show.IsAnime).Status == WatchStatus.Dropped, "a waiting change shows on its own show only");
    await service.FlushAsync();
    Expect(animeList.Saved.Count == 0, "and never reaches the anime");

    async Task<(WatchlistService, WatchStore)> Aired(FakeSite site, string id, int season, int episodes, WatchedEpisode? seen = null)
    {
        var clock = new FakeTime();
        string Video(int part, int number) => $"{{\"id\":\"{id}:{part}:{number}\",\"season\":{part},\"number\":{number},\"name\":\"Part\",\"released\":\"{clock.GetUtcNow().AddDays(-9):yyyy-MM-ddTHH:mm:ssZ}\"}}";
        var web = new FakeWeb { [$"{id}.json"] = $"{{\"meta\":{{\"videos\":[{string.Join(',', Enumerable.Range(1, season).SelectMany(part => Enumerable.Range(1, episodes).Select(number => Video(part, number))))}]}}}}" };
        var kept = new WatchStore(NewFolder());
        var made = new WatchlistService(kept, new AirDates(new AniListClient(new HttpClient(web)), new CinemetaClient(new HttpClient(web)), clock), clock);

        if (seen is not null)
            kept.Add([seen with { At = clock.GetUtcNow() }]);

        made.For("s").Register(site);
        await made.RefreshAsync();
        await made.LoadAirAsync([.. made.Shows]);

        return (made, kept);
    }

    var tv = new FakeSite { Found = Entry("", "Lost", 0) with { Status = null } };
    (service, store) = await Aired(tv, "tt9", 5, 10, Watched("Lost", 5, 3, time.GetUtcNow()) with { Ids = new Dictionary<string, string> { ["imdb"] = "tt9" } });
    Expect(service.AirOf(service.Shows.Single()) is { Episodes.Count: 50 }, "the air dates are known");
    service.MarkWatched(service.Shows.Single(), new EpisodeRef(5, 4));
    await service.FlushAsync();
    Expect(tv.Saved.Single().Change.Watched.SequenceEqual([new(5, 4)]), "a show new to a site gets only the marked episode");

    tv = new FakeSite { Entries = [Entry("1", "Lost", 5) with { LastWatched = new(1, 5), Next = new(1, 6) }] };
    (service, time, store) = Service(("s", tv));
    foreach (var number in new[] { 2, 3 })
        service.For("s").Report(new SyncReport(new NowPlaying { Title = "Lost", Kind = MediaKind.Episode, Season = 5, Episode = number }, SyncOutcome.Failed));
    await service.RetryAsync(service.Shows.Single(), "s");
    Expect(tv.Saved.Single().Change.Watched.SequenceEqual([new(5, 2), new(5, 3)]), "trying again sends only the episodes that failed");
    Expect(store.History.All(episode => episode.Sites["s"] == SyncOutcome.Synced), "and all of them count as synced then");

    var own = new FakeSite(animeOnly: true) { Entries = [AnimeEntry("21", "One Piece", 1154, null)] };
    var counting = new FakeSite { Entries = [AnimeEntry("7", "One Piece", 1154, 1155)] };
    (service, _, _) = Service(("a", own), ("s", counting));
    service.MarkWatched(service.Shows.Single(), new EpisodeRef(null, 1155));
    await service.FlushAsync();
    Expect(own.Saved.Single().Change is { Progress: 1155, Status: null }, "another site's episode count doesn't complete a show");

    var part = new FakeSite(animeOnly: true);
    (service, _, _) = Service(("a", part));
    service.For("a").Report(new SyncReport(new NowPlaying { Title = "Sword", Kind = MediaKind.Episode, Season = 2, Episode = 14, Genres = ["Anime"] }, SyncOutcome.NoMatch));
    service.Pick(service.Notices.Single().Show, "a", AnimeEntry("42", "Sword Season 2 Part 2", 0) with { Status = null });
    Expect(service.Pending!.Text == "Episode 14 isn’t part of it, so it wasn’t marked. Aura remembers this show.", "the message says the episode wasn't marked");
    await service.FlushAsync();
    Expect(part.Saved.Single().Change is { Progress: null, Status: WatchStatus.Watching } && service.Notices.Count == 0, "a picked season that is shorter isn't completed");

    var rewatching = new FakeSite(animeOnly: true) { Entries = [AnimeEntry("1", "Sword", 3)] };
    var done = new FakeSite { Entries = [AnimeEntry("11", "Sword", 12) with { Status = WatchStatus.Completed, ChangedAt = DateTimeOffset.UnixEpoch }] };
    (service, _, _) = Service(("a", rewatching), ("s", done));
    service.For("a").Report(new SyncReport(new NowPlaying { Title = "Sword", Kind = MediaKind.Episode, Season = 1, Episode = 4, Genres = ["Anime"] }, SyncOutcome.Failed));
    await service.RetryAsync(service.Shows.Single(), "a");
    Expect(rewatching.Saved.Single().Change is { Progress: 4, Status: null }, "trying again during a rewatch sends the failed episode");

    var other = new FakeSite { Entries = [Entry("1", "Futurama", 80) with { Ids = new Dictionary<string, string> { ["imdb"] = "tt8" }, LastWatched = new(8, 2), Next = new(8, 3) }] };
    (service, store) = await Aired(other, "tt8", 11, 1);
    Expect(service.AirOf(service.Shows.Single()) is { Episodes.Count: 11 }, "the air dates number the seasons differently");
    service.MarkWatched(service.Shows.Single(), new EpisodeRef(8, 3));
    await service.FlushAsync();
    Expect(other.Saved.SingleOrDefault().Change?.Watched.SequenceEqual([new(8, 3)]) == true && store.History.SingleOrDefault()?.Episode == 3, "an episode the air dates don't know is sent all the same");

    Check(wrong.Length == 0, string.Join(Environment.NewLine + "        ", wrong));
}

static async Task ShowPageListsEpisodes()
{
    var time = new FakeTime();
    string Video(int season, int number, int days) =>
        $"{{\"id\":\"tt9:{season}:{number}\",\"season\":{season},\"number\":{number},\"name\":\"Part {number}\",\"released\":\"{time.GetUtcNow().AddDays(days):yyyy-MM-ddTHH:mm:ssZ}\"}}";
    string Meta(string id, IEnumerable<string> videos) => $"{{\"meta\":{{\"videos\":[{string.Join(',', videos)}]}}}}";
    var web = new FakeWeb
    {
        ["graphql"] = $$$"""
            {"data":{"Page":{"media":[{"id":12,"idMal":null,"status":"RELEASING","episodes":25,"nextAiringEpisode":{"episode":12,"airingAt":{{{time.GetUtcNow().AddHours(-1).ToUnixTimeSeconds()}}}}},
              {"id":13,"idMal":null,"status":"FINISHED","episodes":12,"nextAiringEpisode":null}] } } }
            """,
        ["tt9.json"] = Meta("tt9", Enumerable.Range(1, 10).Select(number => Video(1, number, number <= 7 ? -20 + number : number))),
        ["tt7.json"] = Meta("tt7", [Video(1, 1, -90), Video(2, 1, 200)]),
        ["tt8.json"] = Meta("tt8", [Video(1, 1, -90), Video(1, 2, -80), Video(2, 1, -9), Video(2, 2, -2)])
    };
    var store = new WatchStore(NewFolder());
    var service = new WatchlistService(store, new AirDates(new AniListClient(new HttpClient(web)), new CinemetaClient(new HttpClient(web)), time), time);
    Dictionary<string, string> Imdb(string id) => new() { ["imdb"] = id };
    var tv = new FakeSite("Tv Site")
    {
        Entries =
        [
            Entry("1", "Dexter", 1) with { Ids = Imdb("tt9"), LastWatched = new(1, 1), Next = new(1, 2) },
            Entry("2", "Heat", 0) with { Kind = MediaKind.Movie, Status = WatchStatus.Planning },
            Entry("3", "Lupin", 4) with { Ids = Imdb("tt8"), Status = WatchStatus.Completed },
            Entry("4", "Waiting", 1) with { Ids = Imdb("tt7"), LastWatched = new(1, 1) }
        ]
    };
    var anime = new FakeSite("Anime Site", animeOnly: true) { Entries = [AnimeEntry("10", "Sword", 9), AnimeEntry("11", "Sword II", 0), AnimeEntry("12", "Bow", 3, 25) with { Ids = new Dictionary<string, string> { ["anilist"] = "12" } }, AnimeEntry("13", "Axe", 3) with { Ids = new Dictionary<string, string> { ["anilist"] = "13" } }] };
    service.For("tv").Register(tv);
    service.For("anime").Register(anime);
    await service.RefreshAsync();
    ShowPage Page(string title) => new(service.Shows.Single(show => show.Title == title), service, id => id, _ => null);

    await service.LoadAirAsync([.. service.Shows]);
    var page = Page("Dexter");
    Check(page.Sites.Select(site => site.Name).SequenceEqual(["Tv Site"]), "a TV show lists no anime site");
    Check(page.Episodes.Count == 7 && page.Episodes[0].Number == 7 && page.Episodes[^1].Number == 1, "only aired episodes, newest first");
    Check(page.Episodes.Select(episode => episode.CanMark).SequenceEqual([true, true, true, true, true, false, false]), "the next episode has its own button");
    Check(page.Episodes[0] is { Name: "Part 7", Detail: "Not watched" } && page.Episodes[^1].Detail == "Watched", "an episode says if it was watched");
    Check(page.Head.Look is { Progress: "Episode 1 of 10 watched · 6 episodes to watch", NextText: "Mark episode 2 watched" } && page.Head.Look.Facts.StartsWith("Season 1 · Still airing, episode 8 "), "the head sums it up: " + page.Head.Look);
    var waiting = new ShowPage(service.Shows.Single(show => show.Title == "Waiting"), service, id => id, _ => null);
    Check(waiting.Head.Look.Facts.StartsWith("Season 2 · Starts on "), "a season to come is named once: " + waiting.Head.Look.Facts);
    var movie = Page("Heat");
    Check(movie.Episodes.Count == 0 && movie.Head.Statuses.Count == 3 && movie.Head.NextText is null, "a movie has three statuses and no episodes");
    var lupin = Page("Lupin");
    Check(lupin.Episodes.All(episode => episode.Detail == "Watched") && lupin.Items.OfType<GroupHeader>().Select(header => header.Title).SequenceEqual(["Synced to", "Season 2", "Season 1"]), "a completed show was watched, season by season");
    Check(ShowProgress.Of(service.Shows.Single(show => show.Title == "Lupin"), service.AirOf(service.Shows.Single(show => show.Title == "Lupin"))) is { Season: 2, At: 2, Total: 2, Left: 0 }, "a completed show has nothing left");
    var sword = Page("Sword");
    Check(sword.Sites.Select(site => site.Name).SequenceEqual(["Anime Site", "Tv Site"]), "an anime lists every site");
    Check(sword.Episodes.Count == 9 && sword.Sites[0] is { Text: "Watching, 9 episodes", Trouble: null }, "without air dates an anime lists what was watched");
    Check(sword.Sites[1] is { Text: "Not on your list", Entry: null }, "a site without the show says so");

    Check(!Page("Bow").Head.Look.Facts.Contains("All episodes out") && Page("Axe").Head.Look.Facts.Contains("All episodes out"), "an anime between two episodes isn't finished");

    service.For("anime").Report(new SyncReport(new NowPlaying { Title = "Lost Show", Kind = MediaKind.Episode, Season = 1, Episode = 3, Genres = ["Anime"] }, SyncOutcome.NoMatch));
    var lost = Page("Lost Show");
    var line = lost.Sites[0];
    Check(line is { Trouble: "No match found for this show", IsPicking: false }, "a missing match says so");
    line.IsPicking = true;
    Check(line.Query == "Lost Show", "the search starts with the show's title");
    await line.SearchAsync("sword");
    Check(line.Results.Select(result => result.Title).SequenceEqual(["Sword", "Sword II"]), "the search asks the site");
    line.Pick(line.Results[1]);
    lost.Update();
    Check(!line.IsPicking && lost.Sites[0] is { Trouble: null, Entry.Id: "11" } && lost.Sites[0] == line, "a pick closes the search and shows up at once");
    service.Undo();
    lost.Update();
    Check(lost.Sites[0].Trouble is not null, "and can be undone");
    anime.Error = new HttpRequestException("offline");
    await line.SearchAsync("sword");
    Check(line is { Results.Count: 0, Note: "Anime Site can’t be reached right now." }, "a failed search says so");
}

static void RowsAreArranged()
{
    var now = new DateTimeOffset(new DateTime(2026, 12, 20, 15, 0, 0));
    WatchedEpisode Seen(string title, int episode, double daysAgo) => Watched(title, 1, episode, now.AddDays(-daysAgo)) with { IsAnime = true };
    WatchedEpisode[] history = [Seen("Playing show", 1, 0.1), Seen("Sword", 9, 1), Seen("Witch", 11, 3), Seen("Lupin", 1, 8)];
    var lists = new Dictionary<string, SiteList>
    {
        ["a"] = new(now, [AnimeEntry("1", "Witch", 11, null), AnimeEntry("2", "Nia Liston", 10, 25), AnimeEntry("3", "Dexter", 1, 10), AnimeEntry("4", "Lupin", 1, 8),
            AnimeEntry("5", "Sword", 9), AnimeEntry("6", "Playing show", 1, 10), AnimeEntry("7", "Last Boss", 0) with { Status = WatchStatus.Planning }])
    };
    var airs = new Dictionary<string, AirInfo>
    {
        ["Witch"] = new(null, 11, new(null, 12), now.AddDays(3), [], now),
        ["Nia Liston"] = new(25, 11, new(null, 12), now.AddDays(2), [], now),
        ["Dexter"] = new(10, 7, new(null, 8), now.AddDays(1), [], now),
        ["Playing show"] = new(10, 7, new(null, 8), now.AddDays(1), [], now),
        ["Sword"] = new(12, 12, null, null, [], now)
    };
    var playing = new MediaUpdate("check-video", new NowPlaying
    {
        Title = "Playing show", Kind = MediaKind.Episode, Season = 1, Episode = 2, EpisodeTitle = "Fallen", State = PlaybackState.Paused,
        Position = new TimeSpan(0, 12, 40), Duration = new TimeSpan(0, 59, 29)
    }, now);
    var context = new WatchContext(ShowMerger.Merge(lists, history, (_, _) => null), playing, show => airs.GetValueOrDefault(show.Title), (_, _) => [], id => id == "check-video" ? "Stremio" : id, now) { View = WatchView.Large };
    var items = WatchRows.Shows(context, WatchStatus.Watching, "");
    Check(Headers(items).SequenceEqual(["Still airing", "All episodes out"]), "Watching has two groups, and none for what plays");
    Check(Rows(items, "Still airing").SequenceEqual(["Playing show", "Dexter", "Nia Liston", "Witch"]), "the next episode comes first");
    Check(Rows(items, "All episodes out").SequenceEqual(["Sword", "Lupin"]), "then what was watched last");
    var dexter = items.OfType<ShowRow>().Single(row => row.Look.Title == "Dexter").Look;
    Check(dexter is { Count: "1 / 10", When: "Episode 8 tomorrow", Detail: "6 episodes to watch", NextText: "Ep 2", Aired: 0.7, Watched: 0.1 }, "an airing row says what's next");
    var witch = items.OfType<ShowRow>().Single(row => row.Look.Title == "Witch").Look;
    Check(witch is { Count: "11 / ?", Detail: "You're up to date", NextText: null, Watched: 1 }, "an unknown total has no end");
    var sword = items.OfType<ShowRow>().Single(row => row.Look.Title == "Sword").Look;
    Check(sword is { When: "Yesterday in Stremio", Detail: "3 episodes to watch" }, "a finished season says when it was watched");
    var lupin = items.OfType<ShowRow>().Single(row => row.Look.Title == "Lupin").Look;
    Check(lupin is { When: "Dec 12 in Stremio", Detail: "7 episodes left", NextText: "Ep 2" }, "without air dates the total counts");

    var found = WatchRows.Shows(context, WatchStatus.Dropped, "l");
    Check(Headers(found).SequenceEqual(["Search results"]) && Rows(found, "Search results").Order().SequenceEqual(["Last Boss", "Lupin", "Nia Liston", "Playing show"]), "search looks through every status");
    Check(WatchRows.Shows(context, WatchStatus.Paused, "") is [EmptyNote { Title: "Nothing in Paused" }], "an empty list says so");
    CinemetaEpisode Part(int season, int number, double inDays) => new(season, number, "Part", now.AddDays(inDays));
    AirInfo Tv(params CinemetaEpisode[] parts) => new(parts.Length, parts.Count(part => part.AirsAt <= now),
        parts.Where(part => part.AirsAt > now).Select(part => new EpisodeRef(part.Season, part.Number)).FirstOrDefault(), parts.Where(part => part.AirsAt > now).Select(part => (DateTimeOffset?)part.AirsAt).FirstOrDefault(), parts, now);
    SiteEntry Series(string id, string title, int season, int number) => Entry(id, title, number) with { LastWatched = new(season, number) };
    var seriesAirs = new Dictionary<string, AirInfo>
    {
        ["Silo"] = Tv(Part(3, 1, -90), Part(3, 2, -80), Part(4, 1, 201), Part(4, 2, 208)),
        ["Emily"] = Tv(Part(5, 1, -300), Part(5, 2, -290), Part(6, 1, 4)),
        ["Soon"] = Tv(Part(1, 1, -300), Part(2, 1, 3)),
        ["Break"] = Tv(Part(1, 1, -9), Part(1, 2, 37)),
        ["Unborn"] = new(12, 0, new(null, 1), now.AddDays(60), [], now)
    };
    var waiting = new WatchContext(ShowMerger.Merge(new Dictionary<string, SiteList> { ["s"] = new(now, [Series("1", "Silo", 3, 2), Series("2", "Emily", 5, 1), Series("3", "Soon", 1, 1), Series("4", "Break", 1, 1), AnimeEntry("5", "Unborn", 0)]) }, [], (_, _) => null),
        null, show => seriesAirs[show.Title], (_, _) => [], id => id, now) { View = WatchView.Large };
    var later = WatchRows.Shows(waiting, WatchStatus.Watching, "");
    Check(Rows(later, "Still airing").SequenceEqual(["Soon", "Break"]), "a season counts as airing once it runs or starts within a week");
    Check(Rows(later, "All episodes out").SequenceEqual(["Emily"]), "a show with episodes left isn't waiting for the next season");
    Check(Headers(later).Last() == "Coming later" && Rows(later, "Coming later").SequenceEqual(["Unborn", "Silo"]), "a season months away waits at the end");
    Check(later.OfType<ShowRow>().Last().Look is { When: "Season 4 on Jul 9, 2027", Detail: "You're up to date" }, "and says when it starts");

    airs["Dexter"] = airs["Dexter"] with { Season = new("FALL", 2026) };
    airs["Sword"] = airs["Sword"] with { Season = new("FALL", 2026) };
    airs["Nia Liston"] = airs["Nia Liston"] with { Season = new("SUMMER", 2026) };
    airs["Playing show"] = airs["Playing show"] with { Season = new("FALL", 2026) };
    Check(!Headers(WatchRows.Shows(context, WatchStatus.Watching, "")).Contains("Current season"), "the current season is only shown when it's on");
    var seasonal = WatchRows.Shows(context with { SeasonOnTop = true }, WatchStatus.Watching, "");
    Check(Headers(seasonal).SequenceEqual(["Current season", "Still airing", "All episodes out"]), "the current season comes first");
    Check(seasonal.OfType<GroupHeader>().First().Hint == "Fall 2026 · Next episode first", "it names the season");
    Check(Rows(seasonal, "Current season").SequenceEqual(["Playing show", "Dexter", "Sword"]) && Rows(seasonal, "Still airing").SequenceEqual(["Nia Liston", "Witch"]) && Rows(seasonal, "All episodes out").SequenceEqual(["Lupin"]), "its anime aren't listed twice");
    Check(!Headers(WatchRows.Shows(context with { SeasonOnTop = true }, WatchStatus.Planning, "")).Contains("Current season"), "only what is being watched is in it");

    var days = WatchRows.History(context, history, "");
    Check(Headers(days).SequenceEqual(["Today", "Yesterday", "Thursday, December 17", "Saturday, December 12"]), "the history is grouped by local day");
    Check(days.OfType<HistoryRow>().First().Look is { Title: "Playing show", Sub: "Season 1 · Episode 1", Source: "Stremio" }, "a history row says what was watched where");
    Check(WatchRows.History(context, history, "sword").OfType<HistoryRow>().Count() == 1, "search works in the history");

    var shown = new System.Collections.ObjectModel.ObservableCollection<WatchItem>(items);
    var kept = shown.OfType<ShowRow>().Single(row => row.Look.Title == "Sword");
    var further = new Dictionary<string, SiteList> { ["a"] = new(now, [.. lists["a"].Entries.Select(entry => entry.Title == "Sword" ? entry with { Progress = 10 } : entry)]) };
    var watched = WatchRows.Shows(context with { Shows = ShowMerger.Merge(further, history, (_, _) => null), SeasonOnTop = true }, WatchStatus.Watching, "");
    WatchRows.Show(shown, watched);
    Check(shown.Select(item => item.Id).SequenceEqual(watched.Select(item => item.Id)) && shown.Contains(kept), "an update keeps the rows that stay");
    Check(kept is { Look.NextText: "Ep 11", Next.Number: 11 }, "and their button marks the episode it names");

    SiteMark good = new("AniList", null, false, "AniList is up to date"), bad = new("Simkl", null, true, "Simkl: No match found for this show");
    var marked = context with { MarksOf = (show, _) => show.Title == "Sword" ? [good, bad] : [good] };
    var lines = WatchRows.Shows(marked with { View = WatchView.Lines }, WatchStatus.Watching, "");
    Check(lines.OfType<ShowRow>().Count() == 6 && lines.OfType<ShowRow>().All(row => row is SlimRow), "Lines has a slim row for every show");
    SlimRow Slim(string title) => lines.OfType<SlimRow>().Single(row => row.Look.Title == title);
    Check(Slim("Dexter").Look is { ShortDetail: "6 to watch", ShortSub: "", When: "Episode 8 tomorrow" } && Slim("Witch").Look.ShortDetail == "Up to date", "its texts are short");
    Check(Slim("Dexter").Marks.Count == 0 && Slim("Sword").Marks.SequenceEqual([bad]), "it only marks what didn't sync");
    Check(lines.OfType<ShowRow>().First().IsFirst && !items.Select(item => item.Id).Intersect(lines.OfType<ShowRow>().Select(row => row.Id)).Any(), "its rows are never mixed with large ones");

    var covers = WatchRows.Shows(marked with { View = WatchView.Covers }, WatchStatus.Watching, "");
    ShowRow Cover(string title) => covers.OfType<CoverRow>().SelectMany(row => row.Covers).Single(row => row.Look.Title == title);
    Check(Headers(covers).SequenceEqual(["Still airing", "All episodes out"]) && covers.OfType<CoverRow>().Select(row => row.Covers.Count).SequenceEqual([4, 2]), "Covers keeps the groups");
    Check(Cover("Dexter").Look is { Brief: "Ep 8 · tomorrow", IsComing: true, Tip: "Dexter\nSeason 1 · 1 / 10" } && Cover("Nia Liston").Look.Brief == "Ep 12 · Tue", "a cover says what's next");
    Check(Cover("Sword").Look is { Brief: "3 to watch", IsComing: false } && Cover("Sword").Marks.SequenceEqual([good, bad]), "or what is left, and where it is synced");
    Check(WatchRows.Shows(waiting with { View = WatchView.Covers }, WatchStatus.Watching, "").OfType<CoverRow>().Last().Covers[^1].Look.Brief == "S4 · Jul 9, 2027", "or when a season starts");

    var many = new Dictionary<string, SiteList> { ["a"] = new(now, [.. Enumerable.Range(1, 10).Select(number => AnimeEntry($"{number}", $"Show {number}", 12, 12) with { Status = WatchStatus.Completed })]) };
    var shelf = WatchRows.Shows(new WatchContext(ShowMerger.Merge(many, [], (_, _) => null), null, _ => null, (_, _) => [], id => id, now), WatchStatus.Completed, "");
    Check(shelf.OfType<CoverRow>().Select(row => row.Covers.Count).SequenceEqual([8, 2]) && shelf.OfType<CoverRow>().First().Covers[0].Look.Brief == "Season 1", "eight covers fit side by side, and Covers is the default");
    var row = shelf.OfType<CoverRow>().First();
    var first = row.Covers[0];
    row.Take(WatchRows.Shows(new WatchContext(ShowMerger.Merge(many, [], (_, _) => null), null, _ => null, (_, _) => [good], id => id, now), WatchStatus.Completed, "").OfType<CoverRow>().First());
    Check(ReferenceEquals(row.Covers[0], first) && first.Marks.Count == 1, "an update keeps the covers that stay");

    static IEnumerable<string> Headers(IEnumerable<WatchItem> items) => items.OfType<GroupHeader>().Select(header => header.Title);
    static IEnumerable<string> Rows(IEnumerable<WatchItem> items, string group) =>
        items.SkipWhile(item => item is not GroupHeader header || header.Title != group).Skip(1).TakeWhile(item => item is not GroupHeader).OfType<ShowRow>().Select(row => row.Look.Title);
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

    public Action? WhileReading { get; set; }

    public Func<SiteEntry, SiteChange, SiteEntry>? Answer { get; set; }

    public Task<IReadOnlyList<SiteEntry>> ReadAsync(CancellationToken cancellationToken)
    {
        Reads++;
        WhileReading?.Invoke();
        return Error is null ? Task.FromResult<IReadOnlyList<SiteEntry>>([.. Entries]) : Task.FromException<IReadOnlyList<SiteEntry>>(Error);
    }

    public Task<IReadOnlyList<SiteEntry>> SearchAsync(string text, CancellationToken cancellationToken) =>
        Error is null ? Task.FromResult<IReadOnlyList<SiteEntry>>([.. Entries.Where(entry => entry.Title.Contains(text, StringComparison.OrdinalIgnoreCase))]) : Task.FromException<IReadOnlyList<SiteEntry>>(Error);

    public Task<SiteEntry?> FindAsync(NowPlaying media, CancellationToken cancellationToken) => Task.FromResult(Found);

    public Task<SiteEntry> SaveAsync(SiteEntry entry, SiteChange change, CancellationToken cancellationToken)
    {
        if (Error is not null)
            return Task.FromException<SiteEntry>(Error);

        Saved.Add((entry, change));
        return Task.FromResult(Answer is { } answer ? answer(entry, change) : entry with { Status = change.Status ?? entry.Status, Progress = change.Progress ?? entry.Progress });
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

sealed class FakeWeb : HttpMessageHandler
{
    private readonly Dictionary<string, string> _answers = [];

    public int Requests { get; private set; }

    public string this[string address]
    {
        set => _answers[address] = value;
    }

    public void Clear() => _answers.Clear();

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Requests++;
        var address = request.RequestUri!.AbsoluteUri.Contains("graphql") ? "graphql" : request.RequestUri.Segments[^1];

        return _answers.TryGetValue(address, out var answer)
            ? Task.FromResult(new HttpResponseMessage { Content = new StringContent(answer) })
            : Task.FromException<HttpResponseMessage>(new HttpRequestException("offline"));
    }
}
