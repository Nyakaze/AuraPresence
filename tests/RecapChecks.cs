#:property TargetFramework=net10.0-windows10.0.19041.0
#:property UseWPF=true
#:property PublishAot=false
#:project ../src/Aura.Presence.App/Aura.Presence.App.csproj

using System.IO;
using Aura.Presence.App.Arbitration;
using Aura.Presence.App.Recap;
using Aura.Presence.App.Ui;
using Aura.Presence.Sdk;

const string Root = "aura-recap-checks-";

GamesAreSaved();
SleepAndCrashes();
MidnightSplits();
CardsAreSaved();
VideosAreSaved();
TheSwitchCounts();
ArbiterPassesCardsOn();
TotalsAreReadable();

foreach (var folder in Directory.GetDirectories(Path.GetTempPath(), Root + "*"))
    Directory.Delete(folder, recursive: true);

Console.WriteLine("All recap checks passed.");

static void GamesAreSaved()
{
    var (time, recap, folder) = Fresh();
    recap.GameStarted(1, "Final Fantasy", false, null);
    recap.GameStarted(2, "Final Fantasy", false, null);
    recap.GameStarted(3, "Secret", true, null);
    recap.Front(1, null);
    Run(time, recap, 10);
    recap.Front(99, null);
    Run(time, recap, 5);
    recap.GameClosed(1);
    Run(time, recap, 5);
    recap.GameClosed(2);
    Run(time, recap, 30);

    var day = Today(folder);
    var game = day.Games.Single(game => game.Game == "Final Fantasy");
    Check(game is { Hidden: false, Continued: false, Open.TotalMinutes: 20, Front.TotalMinutes: 10 }, "open and front time are saved, two processes count once");
    Check(game.End - game.Start == TimeSpan.FromMinutes(20), "a session ends with its last process");
    Check(day.Games.Single(game => game.Game == "Secret") is { Hidden: true, Open.TotalMinutes: 50 }, "a game hidden in Discord is saved and marked");

    recap.GameStarted(4, "Final Fantasy", false, null);
    Run(time, recap, 3);
    Check(Today(folder).Games.Count(game => game.Game == "Final Fantasy") == 2, "playing again later is a new session");
}

static void SleepAndCrashes()
{
    var (time, recap, folder) = Fresh();
    recap.GameStarted(1, "Game", false, null);
    Run(time, recap, 10);
    time.Now += TimeSpan.FromHours(3);
    recap.Save();
    Run(time, recap, 10);
    var sessions = Today(folder).Games;
    Check(sessions.Count == 2 && sessions.Sum(game => game.Open.TotalMinutes) == 20, "time asleep doesn't count, and waking up starts a new session");

    time.Now += TimeSpan.FromSeconds(40);
    recap.Save();
    Check(Math.Abs(Today(folder).Games.Sum(game => game.Open.TotalMinutes) - 20 - 40 / 60.0) < 0.001, "saving at shutdown keeps the time up to then");

    var again = new RecapRecorder(new RecapStore(folder), time);
    time.Now += TimeSpan.FromMinutes(2);
    again.GameStarted(1, "Game", false, null);
    Run(time, again, 5);
    Check(Today(folder).Games.Count == 2, "a short restart of Aura carries the session on");

    time.Now -= TimeSpan.FromHours(1);
    again.Save();
    Check(Today(folder).Games.Sum(game => game.Open.TotalMinutes) is > 25 and < 26, "a clock set back adds nothing");
}

static void MidnightSplits()
{
    var (time, recap, folder) = Fresh();
    time.Now = new DateTimeOffset(2026, 12, 31, 23, 50, 30, TimeSpan.Zero);
    recap.Save();
    recap.GameStarted(1, "Game", false, null);
    _ = recap.SeeAsync(new MediaUpdate("video", Episode(), time.Now));
    Run(time, recap, 20);
    var store = new RecapStore(folder);
    var old = store.Load(new DateOnly(2026, 12, 31));
    var fresh = store.Load(new DateOnly(2027, 1, 1));
    Check(old.Games.Single() is { Continued: false, Open.TotalSeconds: 570 }, "the old year gets its part");
    Check(fresh.Games.Single() is { Continued: true, Open.TotalSeconds: 630 }, "the new year gets the rest, marked as continued");
    Check(old.Shows.Single().Played + fresh.Shows.Single().Played == TimeSpan.FromMinutes(20) && fresh.Shows.Single().Continued, "videos are cut at midnight too");
    Check(recap.Totals is { Games: 1, Since: { Year: 2026 } } totals && totals.Playing == TimeSpan.FromMinutes(20), "the total spans both days");
    Check(Loaded(folder, time).Totals == recap.Totals, "the total survives a restart");
}

static void CardsAreSaved()
{
    var (time, recap, folder) = Fresh();
    recap.GameStarted(1, "League of Legends", false, "league");
    recap.Card("league", "League", Card("Ranked - Ahri", "1/0/0"));
    Run(time, recap, 5);
    recap.Card("league", "League", Card("Ranked - Ahri", "2/0/0"));
    Run(time, recap, 2);
    recap.Card("league", "League", Card("Ranked - Ahri", "1/0/0"));
    Run(time, recap, 1);
    recap.Card("league", "League", null);
    Run(time, recap, 4);
    var game = Today(folder).Games.Single();
    Check(game is { Game: "League of Legends", Open.TotalMinutes: 12 }, "a plugin's card belongs to its game");
    Check(game.Cards.Count == 2 && game.Cards.Single(card => card.State == "1/0/0") is { Details: "Ranked - Ahri", Shown.TotalMinutes: 6 }, "every different card is saved once with its time");
    Check(game.Cards[0].LargeImage is { Text: "Map" }, "the picture text is saved");

    recap.GameClosed(1);
    recap.Card("mod", "Some Emulator", Card("Level 1", null));
    recap.Front(7, "mod");
    Run(time, recap, 3);
    recap.Card("mod", "Some Emulator", null);
    recap.Card("tv", "Player", Card("A show", null) with { Kind = ActivityKind.Watching });
    recap.Card("songs", "Music", Card("A song", null) with { Kind = ActivityKind.Listening });
    Run(time, recap, 3);
    Check(Today(folder).Games is [_, { Game: "Some Emulator", Open.TotalMinutes: 3, Front.TotalMinutes: 3 }], "a plugin's game Discord doesn't know counts, shows and music don't");

    recap.Card("mod", "Busy", Card("Level", null));

    for (var second = 0; second < 2500; second++)
    {
        recap.Card("mod", "Busy", Card("Level", $"{second}"));
        time.Now += TimeSpan.FromSeconds(1);
    }

    recap.Save();
    var busy = Today(folder).Games.Single(game => game.Game == "Busy");
    Check(busy.Cards.Count == 1001 && busy.Cards[^1] is { Details: "Level", State: null, Shown.TotalSeconds: 1500 }, "a card that changes all the time stays small but keeps its time");
}

static void VideosAreSaved()
{
    var (time, recap, folder) = Fresh();
    _ = recap.SeeAsync(new MediaUpdate("video", Episode(), time.Now));
    Run(time, recap, 10);
    _ = recap.SeeAsync(new MediaUpdate("video", Episode() with { State = PlaybackState.Paused }, time.Now));
    Run(time, recap, 3);
    _ = recap.SeeAsync(new MediaUpdate("video", Episode() with { Ids = new Dictionary<string, string> { ["mal"] = "5" } }, time.Now));
    Run(time, recap, 2);
    _ = recap.SeeAsync(new MediaUpdate("video", Episode() with { Episode = 10 }, time.Now));
    Run(time, recap, 4);
    _ = recap.SeeAsync(new MediaUpdate("video", new NowPlaying { Title = "Song", Kind = MediaKind.Track }, time.Now));
    Run(time, recap, 4);
    _ = recap.SeeAsync(new MediaUpdate("video", null, time.Now));
    Run(time, recap, 4);
    var shows = Today(folder).Shows;
    Check(shows.Count == 2 && shows[0] is { Title: "Sword", Season: 2, Episode: 9, Source: "video", Played.TotalMinutes: 12 }, "a pause doesn't count and doesn't split the episode");
    Check(shows[0].Ids["mal"] == "5", "IDs that come later are added");
    Check(shows[1] is { Episode: 10, Played.TotalMinutes: 4 }, "the next episode is its own entry, music isn't saved");
    Check(recap.Totals is { Watching.TotalMinutes: 16, Games: 0 }, "watch time adds up");
}

static void TheSwitchCounts()
{
    var (time, recap, folder) = Fresh();
    recap.GameStarted(1, "Game", false, null);
    Run(time, recap, 10);
    recap.Enabled = false;
    Run(time, recap, 10);
    recap.Enabled = true;
    Run(time, recap, 5);
    Check(Today(folder).Games.Sum(game => game.Open.TotalMinutes) == 15, "nothing is saved while it is off, what was there stays");
    File.WriteAllText(Path.Combine(folder, "2026-12-01.json"), "{}");
    recap.Delete();
    Check(Directory.GetFiles(folder).Length == 0 && recap.Totals is { Since: null, Games: 0 }, "delete removes every day");
    Run(time, recap, 2);
    Check(Today(folder).Games.Single().Open == TimeSpan.FromMinutes(2), "saving goes on after it");
}

static void ArbiterPassesCardsOn()
{
    var arbiter = new ActivityArbiter();
    var seen = new List<string>();
    arbiter.CardChanged += (source, card) => seen.Add($"{source}:{card?.Details}");
    arbiter.Submit("one", 0, Card("A", null));
    arbiter.Submit("two", 0, Card("B", null));
    arbiter.Withdraw("two");
    Check(seen is ["one:A", "two:B", "two:"], "every card is passed on, also one Discord doesn't show");
}

static void TotalsAreReadable()
{
    var day = new DateOnly(2026, 12, 20);
    Check(PresenceText.Recap(new RecapTotals(null, 0, default, default), 2026) == "Nothing saved yet.", "nothing is said plainly");
    Check(PresenceText.Recap(new RecapTotals(day, 6, TimeSpan.FromHours(42.5), TimeSpan.FromHours(31)), 2026) ==
          "Since December 20: 42 hours in 6 games, 31 hours of shows and movies.", "both are named");
    Check(PresenceText.Recap(new RecapTotals(day, 1, TimeSpan.FromMinutes(61), default), 2027) == "Since December 20, 2026: 1 hour in 1 game.", "one is singular, an older year is named");
    Check(PresenceText.Recap(new RecapTotals(day, 0, default, TimeSpan.FromMinutes(35)), 2026) == "Since December 20: 35 minutes of shows and movies.", "short times are in minutes");
    Check(PresenceText.Recap(new RecapTotals(day, 1, TimeSpan.FromSeconds(20), default), 2026) == "Since December 20: less than a minute in 1 game.", "a moment is less than a minute");
}

static (ManualTime, RecapRecorder, string) Fresh()
{
    var time = new ManualTime();
    var folder = NewFolder();

    return (time, new RecapRecorder(new RecapStore(folder), time), folder);
}

static RecapRecorder Loaded(string folder, TimeProvider time)
{
    var recap = new RecapRecorder(new RecapStore(folder), time);
    recap.LoadPast();

    return recap;
}

static string NewFolder() => Directory.CreateTempSubdirectory(Root).FullName;

static RecapDay Today(string folder) => new RecapStore(folder).Load(new DateOnly(2026, 12, 20));

static NowPlaying Episode() => new() { Title = "Sword", Kind = MediaKind.Episode, Season = 2, Episode = 9 };

static PresenceActivity Card(string details, string? state) =>
    new() { Name = "Card", Details = details, State = state, LargeImage = new PresenceImage("https://example.com/map.png", "Map") };

static void Run(ManualTime time, RecapRecorder recap, int minutes)
{
    for (var minute = 0; minute < minutes; minute++)
    {
        time.Now += TimeSpan.FromMinutes(1);
        recap.Save();
    }
}

static void Check(bool condition, string what)
{
    if (condition)
        return;

    Console.Error.WriteLine($"FAILED: {what}");
    Environment.Exit(1);
}

sealed class ManualTime : TimeProvider
{
    public DateTimeOffset Now { get; set; } = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);

    public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;

    public override DateTimeOffset GetUtcNow() => Now;
}
