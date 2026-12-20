using Aura.Presence.Sdk;

namespace Aura.Presence.App.Watchlist;

public sealed record PastList(DateTimeOffset ReadAt, IReadOnlyList<PastWatch> Watches);

public sealed record SeenBefore(Show Show, string SiteId, int? Season, int? From, int? To, DateTimeOffset At, bool DayOnly = false);

public static class PastWatches
{
    private const int UnknownYear = 1970;

    private static readonly TimeSpan SameWatch = TimeSpan.FromHours(12);
    private static readonly TimeSpan MarkedTogether = TimeSpan.FromMinutes(5);

    public static IReadOnlyList<SeenBefore> Combine(IReadOnlyList<Show> shows, IReadOnlyDictionary<string, PastList> lists)
    {
        var watches = lists.ToDictionary(list => list.Key, list => list.Value.Watches.Where(watch => watch.At.Year > UnknownYear && watch.Episode?.Season != 0).ToLookup(watch => watch.EntryId));

        return [.. shows.SelectMany(show => Of(show, watches)).OrderByDescending(seen => seen.At).ThenByDescending(seen => seen.Season).ThenByDescending(seen => seen.To)];
    }

    private static IEnumerable<SeenBefore> Of(Show show, Dictionary<string, ILookup<string, PastWatch>> watches)
    {
        var known = show.Sites.Where(site => watches.ContainsKey(site.Key))
            .SelectMany(site => WithLastEpisode(show, site.Value, [.. watches[site.Key][site.Value.Id].OrderBy(watch => watch.At)])
                .Select(watch => (SiteId: site.Key, Episode: PlaceOf(show, watch.Episode), watch.At))).ToList();

        if (known.Count == 0)
            return Finished(show);

        if (show.Kind != MediaKind.Movie && show.Episodes is { } total && known.Any(watch => watch.Episode?.Number >= total))
            known.RemoveAll(watch => watch.Episode is null);

        return known.GroupBy(watch => watch.Episode)
            .SelectMany(episode => episode.Where(watch => watch.SiteId == episode.MinBy(first => first.At).SiteId && !SeenByAura(show, watch.Episode, watch.At)))
            .GroupBy(watch => (watch.SiteId, watch.Episode?.Season, HasEpisode: watch.Episode is not null))
            .SelectMany(season => Runs([.. season.OrderBy(watch => watch.At)], (one, next) => next.At - one.At <= MarkedTogether))
            .SelectMany(together => Runs([.. together.OrderBy(watch => watch.Episode?.Number)], (one, next) => next.Episode?.Number == one.Episode?.Number + 1))
            .Select(run => new SeenBefore(show, run[0].SiteId, run[0].Episode?.Season, run[0].Episode?.Number, run[^1].Episode?.Number, run.Max(watch => watch.At)));
    }

    private static IEnumerable<SeenBefore> Finished(Show show)
    {
        var finished = show.Sites.Where(site => site.Value.FinishedOn?.Year > UnknownYear).OrderBy(site => site.Value.FinishedOn).FirstOrDefault();

        return finished.Value?.FinishedOn is { } day && !show.History.Any(episode => DateOnly.FromDateTime(episode.At.LocalDateTime) <= day)
            ? [new SeenBefore(show, finished.Key, null, null, null, new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Local)), DayOnly: true)] : [];
    }

    private static IEnumerable<PastWatch> WithLastEpisode(Show show, SiteEntry entry, IReadOnlyList<PastWatch> watches)
    {
        EpisodeRef? before = null;

        foreach (var watch in watches)
        {
            var last = watch.Episode is null && show.Kind != MediaKind.Movie && before is not null && before.Number == entry.Episodes - 1;
            yield return last ? watch with { Episode = before! with { Number = before.Number + 1 } } : watch;
            before = watch.Episode ?? before;
        }
    }

    private static bool SeenByAura(Show show, EpisodeRef? episode, DateTimeOffset at) =>
        show.History.Any(seen => seen.At - SameWatch <= at && (episode is null || PlaceOf(show, seen.Episode is { } number ? new EpisodeRef(seen.Season, number) : null) == episode));

    private static EpisodeRef? PlaceOf(Show show, EpisodeRef? episode) =>
        episode is null || show.Kind == MediaKind.Movie ? null : episode with { Season = show.IsAnime ? null : episode.Season ?? 1 };

    private static IEnumerable<IReadOnlyList<T>> Runs<T>(IReadOnlyList<T> items, Func<T, T, bool> belongs)
    {
        var run = new List<T>();

        foreach (var item in items)
        {
            if (run.Count > 0 && !belongs(run[^1], item))
            {
                yield return run;
                run = [];
            }

            run.Add(item);
        }

        if (run.Count > 0)
            yield return run;
    }
}
