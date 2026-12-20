using Aura.Presence.Sdk;

namespace Aura.Presence.App.Watchlist;

public sealed record Show(TitleKey Key, string Title, MediaKind Kind, bool IsAnime, IReadOnlyDictionary<string, string> Ids,
    string? PosterUrl, WatchStatus Status, int Progress, int? Episodes, EpisodeRef? LastWatched, EpisodeRef? Next,
    IReadOnlyDictionary<string, SiteEntry> Sites, IReadOnlyList<WatchedEpisode> History)
{
    public IEnumerable<TitleKey> Keys => History.Select(episode => episode.Key).Prepend(Key).Distinct();
}

public static class ShowMerger
{
    private static readonly string[] AnimeIds = [MediaIdKeys.AniList, MediaIdKeys.MyAnimeList, MediaIdKeys.Kitsu, MediaIdKeys.AniDb, MediaIdKeys.Simkl];
    private static readonly string[] OtherIds = [MediaIdKeys.Imdb, MediaIdKeys.Tvdb, MediaIdKeys.Simkl];

    public static IReadOnlyList<Show> Merge(IReadOnlyDictionary<string, SiteList> lists, IReadOnlyList<WatchedEpisode> history,
        Func<TitleKey, string, string?> pick)
    {
        var groups = new Groups();

        foreach (var (siteId, list) in lists.OrderBy(list => list.Key, StringComparer.Ordinal))
        {
            foreach (var entry in list.Entries)
                groups.AddById(siteId, entry);
        }

        groups.JoinByTitle();

        foreach (var episode in history.OrderByDescending(episode => episode.IsAnime))
            groups.Add(episode);

        groups.ApplyPicks([.. lists.Keys], pick);

        return [.. groups.All.Where(group => !group.IsEmpty).Select(group => group.ToShow())];
    }

    public static Show Alone(NowPlaying media, DateTimeOffset at) =>
        Merge(new Dictionary<string, SiteList>(), [WatchedEpisode.Of(media, "", at)], (_, _) => null).Single() with { Progress = 0, History = [], LastWatched = null, Next = null };

    public static Show? Match(IReadOnlyList<Show> shows, NowPlaying media)
    {
        var raw = TitleKey.Of(media.Title, media.Season);

        bool SharesId(Show show) => (show.IsAnime ? AnimeIds : OtherIds).Any(key => media.Ids.TryGetValue(key, out var id) && show.Ids.GetValueOrDefault(key) == id);
        bool SharesTitle(Show show) => (show.Kind == MediaKind.Movie) == (media.Kind == MediaKind.Movie) &&
            show.Keys.Concat(show.Sites.Values.SelectMany(entry => entry.OtherTitles.Prepend(entry.Title)).Select(title => TitleKey.Of(title, null)))
                .Any(key => key == raw || (!show.IsAnime && !media.IsAnime && key.Title == raw.Title));

        return shows.FirstOrDefault(SharesId) ?? shows.Where(show => show.IsAnime).FirstOrDefault(SharesTitle) ?? shows.FirstOrDefault(SharesTitle);
    }

    public static bool Contradict(Show one, Show other) =>
        (one.IsAnime ? AnimeIds : OtherIds).Any(key => one.Ids.TryGetValue(key, out var id) && other.Ids.TryGetValue(key, out var known) && id != known);

    private static TitleKey Series(TitleKey key) => key with { Season = TitleKey.WholeSeries };

    private sealed class Group
    {
        public Dictionary<string, SiteEntry> Sites { get; } = [];

        public List<WatchedEpisode> History { get; } = [];

        public bool IsEmpty => Sites.Count == 0 && History.Count == 0;

        public bool IsAnime => Sites.Values.Any(entry => entry.IsAnime) || History.Any(episode => episode.IsAnime);

        public MediaKind Kind => Sites.Count > 0 ? Sites.Values.First().Kind : History[0].Kind;

        public IEnumerable<KeyValuePair<string, string>> Ids => Sites.Values.SelectMany(entry => entry.Ids).Concat(History.SelectMany(episode => episode.Ids));

        public IEnumerable<TitleKey> RawKeys =>
            Sites.Values.SelectMany(entry => entry.OtherTitles.Prepend(entry.Title)).Select(title => TitleKey.Of(title, null))
                .Concat(History.Select(episode => episode.Key)).Distinct();

        public IEnumerable<TitleKey> Keys => Kind == MediaKind.Movie || IsAnime ? RawKeys : RawKeys.Select(Series).Distinct();

        public bool Contradicts(IEnumerable<KeyValuePair<string, string>> ids)
        {
            var known = Ids.ToLookup(id => id.Key, id => id.Value);

            return ids.Any(id => (IsAnime ? AnimeIds : OtherIds).Contains(id.Key) && known[id.Key].Any() && !known[id.Key].Contains(id.Value));
        }

        public Show ToShow()
        {
            var history = History.OrderByDescending(episode => episode.At).ToList();
            var entries = Sites.OrderBy(site => site.Key, StringComparer.Ordinal).Select(site => site.Value).ToList();
            var furthest = entries.MaxBy(entry => entry.Progress);
            var title = entries.FirstOrDefault()?.Title ?? history[0].Title;
            var key = entries.Count > 0 ? TitleKey.Of(title, null) : history[0].Key;
            var listed = entries.Where(entry => entry.Status is not null).MaxBy(entry => entry.ChangedAt ?? DateTimeOffset.MinValue);
            var last = history.FirstOrDefault();
            var progress = furthest?.Progress
                ?? (IsAnime ? history.Max(episode => episode.Episode ?? 0) : history.DistinctBy(episode => (episode.Season, episode.Episode)).Count());
            var total = entries.Select(entry => entry.Episodes).FirstOrDefault(count => count > 0);
            var counts = IsAnime && Kind != MediaKind.Movie;

            return new Show(
                Kind == MediaKind.Movie || IsAnime ? key : Series(key),
                title,
                Kind,
                IsAnime,
                Ids.DistinctBy(id => id.Key).ToDictionary(),
                entries.Select(entry => entry.PosterUrl).Concat(history.Select(episode => episode.PosterUrl)).FirstOrDefault(url => url is not null),
                listed?.Status ?? (Kind == MediaKind.Movie ? WatchStatus.Completed : WatchStatus.Watching),
                progress,
                total,
                counts ? progress > 0 ? new EpisodeRef(null, progress) : null
                    : furthest?.LastWatched ?? (last is { Episode: { } number } ? new EpisodeRef(last.Season ?? 1, number) : null),
                counts ? total is null || progress < total ? new EpisodeRef(null, progress + 1) : null : furthest?.Next,
                Sites,
                history);
        }
    }

    private sealed class Groups
    {
        private readonly Dictionary<(string, string), List<Group>> _byId = [];
        private readonly Dictionary<(TitleKey, bool), List<Group>> _byTitle = [];

        public List<Group> All { get; } = [];

        public void AddById(string siteId, SiteEntry entry)
        {
            var ids = entry.Ids.Where(id => (entry.IsAnime ? AnimeIds : OtherIds).Contains(id.Key)).ToList();
            var matches = ids.SelectMany(id => _byId.GetValueOrDefault((id.Key, id.Value)) ?? [])
                .Where(group => !group.IsEmpty && group.IsAnime == entry.IsAnime && !group.Sites.ContainsKey(siteId)).Distinct().ToList();
            var target = matches.FirstOrDefault() ?? New();
            target.Sites[siteId] = entry;

            foreach (var other in matches.Skip(1))
                Absorb(target, other);

            IndexIds(target);
        }

        public void JoinByTitle()
        {
            foreach (var group in All.Where(group => !group.IsEmpty))
                IndexTitles(group);

            var seen = new HashSet<Group>();

            foreach (var group in All.Where(group => !group.IsEmpty && group.IsAnime).ToList())
            {
                if (!seen.Add(group))
                    continue;

                var alike = new List<Group> { group };

                for (var i = 0; i < alike.Count; i++)
                    alike.AddRange(alike[i].Keys.SelectMany(key => ByTitle(key, alike[i].Kind)).Where(other => other.IsAnime && seen.Add(other)).ToList());

                var fits = alike.SelectMany(other => other.Sites.Keys).GroupBy(siteId => siteId).All(site => site.Count() == 1) &&
                           alike.All(one => alike.All(other => !one.Contradicts(other.Ids)));

                if (!fits)
                    continue;

                foreach (var other in alike.Skip(1))
                    Absorb(group, other);

                IndexIds(group);
                IndexTitles(group);
            }
        }

        public void Add(WatchedEpisode episode)
        {
            var group = episode.Ids.SelectMany(id => _byId.GetValueOrDefault((id.Key, id.Value)) ?? []).FirstOrDefault(group => !group.IsEmpty)
                ?? Only(ByTitle(episode.Key, episode.Kind).Where(group => group.IsAnime || group.Kind == MediaKind.Movie), episode)
                ?? (episode.IsAnime ? null : Only(ByTitle(Series(episode.Key), episode.Kind), episode))
                ?? New();

            group.History.Add(episode);
            IndexIds(group);
            IndexTitles(group);
        }

        public void ApplyPicks(IReadOnlyList<string> siteIds, Func<TitleKey, string, string?> pick)
        {
            var owners = All.SelectMany(group => group.Sites.Select(site => (Site: (site.Key, site.Value.Id), group))).DistinctBy(owner => owner.Site).ToDictionary(owner => owner.Site, owner => owner.group);

            foreach (var group in All.ToList())
            {
                if (group.IsEmpty)
                    continue;

                var keys = group.RawKeys.Concat(group.Keys).Distinct().ToList();

                foreach (var siteId in siteIds)
                {
                    if (keys.Select(key => pick(key, siteId)).FirstOrDefault(id => id is not null) is not { } picked ||
                        !owners.Remove((siteId, picked), out var owner) || owner == group)
                        continue;

                    if (group.Sites.Remove(siteId, out var replaced))
                        New().Sites[siteId] = replaced;

                    group.Sites[siteId] = owner.Sites[siteId];
                    owner.Sites.Remove(siteId);
                }
            }
        }

        private static Group? Only(IEnumerable<Group> candidates, WatchedEpisode episode) =>
            candidates.Where(group => !group.Contradicts(episode.Ids)).Take(2).ToList() is [var only] ? only : null;

        private IEnumerable<Group> ByTitle(TitleKey key, MediaKind kind) =>
            (_byTitle.GetValueOrDefault((key, kind == MediaKind.Movie)) ?? []).Where(group => !group.IsEmpty);

        private Group New()
        {
            var group = new Group();
            All.Add(group);

            return group;
        }

        private static void Absorb(Group target, Group other)
        {
            if (target == other || other.Sites.Keys.Any(target.Sites.ContainsKey))
                return;

            foreach (var (siteId, entry) in other.Sites)
                target.Sites[siteId] = entry;

            other.Sites.Clear();
        }

        private void IndexIds(Group group)
        {
            var kept = group.IsAnime ? AnimeIds : OtherIds;

            foreach (var id in group.Ids.Where(id => kept.Contains(id.Key)))
                Index(_byId, (id.Key, id.Value), group);
        }

        private void IndexTitles(Group group)
        {
            foreach (var key in group.Keys)
                Index(_byTitle, (key, group.Kind == MediaKind.Movie), group);
        }

        private static void Index<T>(Dictionary<T, List<Group>> index, T key, Group group) where T : notnull
        {
            if (!index.TryGetValue(key, out var groups))
                index[key] = groups = [];

            if (!groups.Contains(group))
                groups.Add(group);
        }
    }
}
