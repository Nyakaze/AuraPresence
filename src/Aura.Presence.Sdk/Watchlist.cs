namespace Aura.Presence.Sdk;

public enum WatchStatus
{
    Watching,
    Planning,
    Paused,
    Completed,
    Dropped
}

public enum SyncOutcome
{
    Synced,
    AlreadyThere,
    Skipped,
    NoMatch,
    Failed
}

public sealed record EpisodeRef(int? Season, int Number);

public sealed record SiteEntry
{
    public required string Id { get; init; }

    public required string Title { get; init; }

    public required Uri Url { get; init; }

    public IReadOnlyList<string> OtherTitles { get; init; } = [];

    public MediaKind Kind { get; init; } = MediaKind.Episode;

    public bool IsAnime { get; init; }

    public IReadOnlyDictionary<string, string> Ids { get; init; } = new Dictionary<string, string>();

    public string? PosterUrl { get; init; }

    public int? Year { get; init; }

    public WatchStatus? Status { get; init; }

    public int Progress { get; init; }

    public int? Episodes { get; init; }

    public EpisodeRef? LastWatched { get; init; }

    public EpisodeRef? Next { get; init; }

    public DateTimeOffset? ChangedAt { get; init; }

    public DateOnly? FinishedOn { get; init; }
}

public sealed record PastWatch(string EntryId, EpisodeRef? Episode, DateTimeOffset At);

public sealed record SiteChange(WatchStatus? Status, int? Progress, IReadOnlyList<EpisodeRef> Watched);

public sealed record SyncReport(NowPlaying Media, SyncOutcome Outcome, SiteEntry? Entry = null, string? Message = null);

public interface IWatchSite
{
    string Name { get; }

    bool AnimeOnly { get; }

    int WatchedPercent { get; }

    Task<IReadOnlyList<SiteEntry>> ReadAsync(CancellationToken cancellationToken);

    Task<IReadOnlyList<SiteEntry>> SearchAsync(string text, CancellationToken cancellationToken);

    Task<SiteEntry?> FindAsync(NowPlaying media, CancellationToken cancellationToken);

    Task<SiteEntry> SaveAsync(SiteEntry entry, SiteChange change, CancellationToken cancellationToken);

    Task<IReadOnlyList<PastWatch>> PastAsync(DateTimeOffset? since, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<PastWatch>>([]);
}

public interface IWatchlist
{
    IDisposable Register(IWatchSite site);

    void Report(SyncReport report);

    string? PickFor(NowPlaying media);
}
