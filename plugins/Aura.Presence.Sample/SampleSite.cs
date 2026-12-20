using System.Collections.Concurrent;
using Aura.Presence.Sdk;

namespace Aura.Presence.Sample;

public sealed class SampleSite : IWatchSite
{
    private const int FinishedShows = 300;

    private readonly ConcurrentDictionary<string, SiteEntry> _entries = new(Shows().Concat(Finished()).ToDictionary(entry => entry.Id));

    public string Name => "Sample List";

    public bool AnimeOnly => false;

    public int WatchedPercent => 80;

    public Task<IReadOnlyList<SiteEntry>> ReadAsync(CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<SiteEntry>>([.. _entries.Values]);

    public Task<IReadOnlyList<SiteEntry>> SearchAsync(string text, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<SiteEntry>>([.. _entries.Values.Where(entry => entry.Title.Contains(text, StringComparison.OrdinalIgnoreCase)).Take(5)]);

    public async Task<SiteEntry?> FindAsync(NowPlaying media, CancellationToken cancellationToken) =>
        (await SearchAsync(media.Title, cancellationToken)).FirstOrDefault();

    public Task<SiteEntry> SaveAsync(SiteEntry entry, SiteChange change, CancellationToken cancellationToken)
    {
        var last = change.Watched.LastOrDefault();

        return Task.FromResult(_entries[entry.Id] = entry with
        {
            Status = change.Status ?? entry.Status,
            Progress = change.Progress ?? entry.Progress,
            LastWatched = last ?? entry.LastWatched,
            Next = last is null ? entry.Next : last with { Number = last.Number + 1 },
            ChangedAt = DateTimeOffset.UtcNow
        });
    }

    private static IEnumerable<SiteEntry> Shows() =>
    [
        Series("1", "Dexter: Resurrection", "tt33043892", new EpisodeRef(1, 1), 1),
        Series("2", "Shadowhunters: The Mortal Instruments", "tt4145054", new EpisodeRef(2, 15), 28),
        Series("3", "Lupin", "tt2531336", new EpisodeRef(1, 1), 1),
        Anime("4", "One Piece", "21", 1100, null, "https://s4.anilist.co/file/anilistcdn/media/anime/cover/medium/bx21-ELSYx3yMPcKM.jpg"),
        Anime("5", "Reincarnated as a Sword", "139587", 9, 12, "https://s4.anilist.co/file/anilistcdn/media/anime/cover/medium/bx139587-rbZVcigCRtHY.jpg"),
        Anime("6", "Frieren: Beyond Journey's End", "154587", 28, 28, "https://s4.anilist.co/file/anilistcdn/media/anime/cover/medium/bx154587-qQTzQnEJJ3oB.jpg") with { Status = WatchStatus.Completed },
        Anime("7", "A Wild Last Boss Appeared!", "186497", 0, 12, null) with { Status = WatchStatus.Planning },
        new() { Id = "8", Title = "Heat", Url = new Uri("https://example.com/8"), Kind = MediaKind.Movie, Status = WatchStatus.Planning,
            Ids = new Dictionary<string, string> { [MediaIdKeys.Imdb] = "tt0113277" } }
    ];

    private static IEnumerable<SiteEntry> Finished() => Enumerable.Range(1, FinishedShows).Select(number => new SiteEntry
    {
        Id = $"finished-{number}",
        Title = $"Finished show {number}",
        Url = new Uri($"https://example.com/finished-{number}"),
        IsAnime = true,
        Status = WatchStatus.Completed,
        Progress = 12,
        Episodes = 12
    });

    private static SiteEntry Series(string id, string title, string imdb, EpisodeRef last, int progress) => new()
    {
        Id = id,
        Title = title,
        Url = new Uri($"https://example.com/{id}"),
        Ids = new Dictionary<string, string> { [MediaIdKeys.Imdb] = imdb },
        Status = WatchStatus.Watching,
        Progress = progress,
        LastWatched = last,
        Next = last with { Number = last.Number + 1 }
    };

    private static SiteEntry Anime(string id, string title, string aniList, int progress, int? episodes, string? poster) => new()
    {
        Id = id,
        Title = title,
        Url = new Uri($"https://example.com/{id}"),
        IsAnime = true,
        Ids = new Dictionary<string, string> { [MediaIdKeys.AniList] = aniList },
        PosterUrl = poster,
        Status = WatchStatus.Watching,
        Progress = progress,
        Episodes = episodes
    };
}
