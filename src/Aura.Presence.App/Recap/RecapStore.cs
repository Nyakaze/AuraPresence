using System.IO;
using System.Globalization;
using Aura.Presence.Sdk;

namespace Aura.Presence.App.Recap;

public sealed record ShownCard(string? Name, string? Details, string? State, PresenceImage? LargeImage, PresenceImage? SmallImage, PresenceParty? Party)
{
    public TimeSpan Shown { get; init; }
}

public sealed record PlayedGame(string Game, DateTimeOffset Start)
{
    public DateTimeOffset End { get; set; } = Start;

    public TimeSpan Open { get; set; }

    public TimeSpan Front { get; set; }

    public bool Hidden { get; set; }

    public bool Continued { get; init; }

    public List<ShownCard> Cards { get; init; } = [];
}

public sealed record WatchedVideo(string Title, int? Season, int? Episode, MediaKind Kind, string Source, DateTimeOffset Start)
{
    public DateTimeOffset End { get; set; } = Start;

    public TimeSpan Played { get; set; }

    public bool Continued { get; init; }

    public string? EpisodeTitle { get; set; }

    public int? Year { get; set; }

    public bool IsAnime { get; set; }

    public string? PosterUrl { get; set; }

    public TimeSpan? Duration { get; set; }

    public Dictionary<string, string> Ids { get; init; } = [];

    public IReadOnlyList<string> Genres { get; set; } = [];
}

public sealed record RecapDay
{
    public List<PlayedGame> Games { get; init; } = [];

    public List<WatchedVideo> Shows { get; init; } = [];
}

public sealed class RecapStore(string folder)
{
    private const string DayFormat = "yyyy-MM-dd";

    private readonly JsonFiles _files = new(AppLog.For("Recap"));

    public IReadOnlyList<DateOnly> Days => Directory.Exists(folder)
        ? [.. Directory.GetFiles(folder, "*.json").Select(Path.GetFileNameWithoutExtension)
            .Where(name => DateOnly.TryParseExact(name, DayFormat, out _)).Select(name => DateOnly.ParseExact(name!, DayFormat)).Order()]
        : [];

    public RecapDay Load(DateOnly day) => _files.Load<RecapDay>(FileOf(day)) ?? new RecapDay();

    public void Save(DateOnly day, RecapDay recap)
    {
        Directory.CreateDirectory(folder);
        _files.Write(FileOf(day), recap);
    }

    public void Delete()
    {
        if (!Directory.Exists(folder))
            return;

        foreach (var file in Directory.GetFiles(folder))
            File.Delete(file);
    }

    private string FileOf(DateOnly day) => Path.Combine(folder, day.ToString(DayFormat, CultureInfo.InvariantCulture) + ".json");
}
