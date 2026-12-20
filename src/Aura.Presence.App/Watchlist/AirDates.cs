using System.Collections.Concurrent;
using System.Globalization;
using Aura.Presence.Sdk;
using Aura.Presence.Services.AniList;
using Aura.Presence.Services.Cinemeta;

namespace Aura.Presence.App.Watchlist;

public sealed record AnimeSeason(string Name, int Year)
{
    private static readonly string[] Names = ["WINTER", "SPRING", "SUMMER", "FALL"];

    public static AnimeSeason Of(DateTimeOffset at) => new(Names[(at.LocalDateTime.Month - 1) / 3], at.LocalDateTime.Year);

    public override string ToString() => $"{Name[0]}{Name[1..].ToLowerInvariant()} {Year}";
}

public sealed record AirInfo(int? Total, int Aired, EpisodeRef? Next, DateTimeOffset? NextAt, IReadOnlyList<CinemetaEpisode> Episodes, DateTimeOffset At,
    AnimeSeason? Season = null)
{
    private static readonly TimeSpan Soon = TimeSpan.FromDays(7);

    public bool HasStarted => Episodes.Count > 0 ? Episodes.Any(episode => episode.Season == Next?.Season && episode.AirsAt <= At) : Aired > 0;

    public bool IsRunning(int left) => NextAt is { } next && (HasStarted || (left == 0 && next - At <= Soon));
}

public sealed record ShowProgress(int? Season, int At, int? Total, int Aired, int Left, EpisodeRef? NextToWatch)
{
    public static ShowProgress Of(Show show, AirInfo? air)
    {
        if (show.Kind == MediaKind.Movie)
            return new ShowProgress(null, 0, null, 0, 0, null);

        if (!show.IsAnime && air is { Episodes.Count: > 0 })
            return OfSeason(show, air);

        var total = show.Episodes ?? air?.Total;
        var aired = show.IsAnime ? air?.Aired ?? 0 : 0;

        return new ShowProgress(show.IsAnime ? null : show.Next?.Season ?? show.LastWatched?.Season, show.Progress, total, aired,
            Math.Max(0, aired - show.Progress), show.IsAnime && show.Progress >= total ? null : show.Next);
    }

    private static ShowProgress OfSeason(Show show, AirInfo air)
    {
        static (int, int) Place(EpisodeRef episode) => (episode.Season ?? 1, episode.Number);
        bool IsAhead(CinemetaEpisode episode) => show.Next is { } next
            ? (episode.Season, episode.Number).CompareTo(Place(next)) >= 0
            : show.LastWatched is { } last ? (episode.Season, episode.Number).CompareTo(Place(last)) > 0 : show.Status != WatchStatus.Completed;

        var ahead = air.Episodes.Where(IsAhead).ToList();
        var next = show.Next ?? (ahead.FirstOrDefault() is { } first ? new EpisodeRef(first.Season, first.Number) : null);
        var season = next?.Season ?? show.LastWatched?.Season ?? air.Episodes[^1].Season;
        var inSeason = air.Episodes.Where(episode => episode.Season == season).ToList();

        return new ShowProgress(season, inSeason.Except(ahead).Count(), inSeason.Count, inSeason.Count(episode => episode.AirsAt <= air.At),
            ahead.Count(episode => episode.AirsAt <= air.At), next);
    }
}

public sealed class AirDates(AniListClient aniList, CinemetaClient cinemeta, TimeProvider? time = null)
{
    private const int ParallelLookups = 4;

    private static readonly TimeSpan Lifetime = TimeSpan.FromHours(6);

    private readonly AppLog _log = AppLog.For("Watchlist");
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly ConcurrentDictionary<(string Kind, string Id), (AniListAiring? Anime, DateTimeOffset At)> _anime = [];
    private readonly ConcurrentDictionary<string, (IReadOnlyList<CinemetaEpisode> Episodes, DateTimeOffset At)> _series = [];

    public AirInfo? For(Show show)
    {
        var now = _time.GetUtcNow();

        if (!show.IsAnime)
        {
            if (Imdb(show) is not { } imdb || !_series.TryGetValue(imdb, out var series))
                return null;

            var coming = series.Episodes.Where(episode => episode.AirsAt > now).MinBy(episode => episode.AirsAt);

            return new AirInfo(series.Episodes.Count, series.Episodes.Count(episode => episode.AirsAt <= now),
                coming is null ? null : new EpisodeRef(coming.Season, coming.Number), coming?.AirsAt, series.Episodes, now);
        }

        if (AnimeId(show) is not { } id || !_anime.TryGetValue(id, out var known) || known.Anime is not { } anime)
            return null;

        var airs = anime.NextAt > now;
        var aired = anime.NextEpisode is { } next ? airs ? next - 1 : next : anime.Status == "FINISHED" ? anime.Episodes ?? 0 : 0;

        return new AirInfo(anime.Episodes, aired, airs ? new EpisodeRef(null, anime.NextEpisode!.Value) : null, airs ? anime.NextAt : null, [], now,
            anime is { Season: { } season, SeasonYear: { } year } ? new AnimeSeason(season, year) : null);
    }

    public async Task LoadAsync(IReadOnlyCollection<Show> shows, CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow();
        var anime = shows.Where(show => show.IsAnime).Select(AnimeId).OfType<(string Kind, string Id)>().Distinct()
            .Where(id => !_anime.TryGetValue(id, out var known) || now - known.At > Lifetime).ToList();
        var series = shows.Where(show => !show.IsAnime && show.Kind != MediaKind.Movie).Select(Imdb).OfType<string>().Distinct()
            .Where(id => !_series.TryGetValue(id, out var known) || now - known.At > Lifetime).ToList();

        await Task.WhenAll(LoadAnimeAsync(anime, now, cancellationToken),
            Parallel.ForEachAsync(series, new ParallelOptions { MaxDegreeOfParallelism = ParallelLookups, CancellationToken = cancellationToken }, async (id, token) =>
            {
                if (await cinemeta.EpisodesAsync(id, token) is { } episodes)
                    _series[id] = ([.. episodes.Where(episode => episode.Season > 0)], now);
            }));
    }

    private async Task LoadAnimeAsync(IReadOnlyCollection<(string Kind, string Id)> ids, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (ids.Count == 0)
            return;

        int[] Numbers(string kind) => [.. ids.Where(id => id.Kind == kind).Select(id => int.Parse(id.Id, CultureInfo.InvariantCulture))];

        try
        {
            var found = await aniList.AiringAsync(Numbers(MediaIdKeys.AniList), Numbers(MediaIdKeys.MyAnimeList), cancellationToken);

            foreach (var (kind, id) in ids)
                _anime[(kind, id)] = (found.FirstOrDefault(anime => (kind == MediaIdKeys.AniList ? anime.Id : anime.MalId)?.ToString(CultureInfo.InvariantCulture) == id), now);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            _log.Warn($"Couldn't load the air dates of {ids.Count} anime: {exception.Message}");
        }
    }

    private static string? Imdb(Show show) => show.Ids.GetValueOrDefault(MediaIdKeys.Imdb) is ['t', 't', ..] id ? id : null;

    private static (string, string)? AnimeId(Show show)
    {
        foreach (var kind in new[] { MediaIdKeys.AniList, MediaIdKeys.MyAnimeList })
        {
            if (show.Ids.TryGetValue(kind, out var id) && int.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out _))
                return (kind, id);
        }

        return null;
    }
}

public static class WhenText
{
    private const int DaysWithoutYear = 60;

    public static string Of(DateTimeOffset at, DateTimeOffset now) => Text(at, now, "'on' dddd", "'on' MMMM d", "'on' MMM d, yyyy");

    public static string Short(DateTimeOffset at, DateTimeOffset now) => Text(at, now, "ddd", "MMM d", "MMM d, yyyy");

    private static string Text(DateTimeOffset at, DateTimeOffset now, string weekday, string date, string farDate)
    {
        var day = at.LocalDateTime.Date;

        return (day - now.LocalDateTime.Date).Days switch
        {
            0 => "today",
            1 => "tomorrow",
            > 1 and < 7 => day.ToString(weekday, CultureInfo.InvariantCulture),
            var days => day.ToString(days > DaysWithoutYear && day.Year != now.LocalDateTime.Year ? farDate : date, CultureInfo.InvariantCulture)
        };
    }
}
