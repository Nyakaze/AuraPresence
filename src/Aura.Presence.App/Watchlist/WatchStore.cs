using System.Text.Json;
using System.Text.Json.Serialization;
using Aura.Presence.Sdk;

namespace Aura.Presence.App.Watchlist;

public sealed record WatchedEpisode(string Title, int? Season, int? Episode, string? EpisodeTitle, MediaKind Kind, bool IsAnime,
    IReadOnlyDictionary<string, string> Ids, string? PosterUrl, string Source, DateTimeOffset At)
{
    public IReadOnlyDictionary<string, SyncOutcome> Sites { get; init; } = new Dictionary<string, SyncOutcome>();

    [JsonIgnore]
    public TitleKey Key => TitleKey.Of(Title, Season);

    public static WatchedEpisode Of(NowPlaying media, string source, DateTimeOffset at) =>
        new(media.Title, media.Season, media.Kind == MediaKind.Movie ? null : media.Episode, media.EpisodeTitle, media.Kind, media.IsAnime, media.Ids,
            media.PosterUrl, source, at);
}

public sealed record SiteList(DateTimeOffset ReadAt, IReadOnlyList<SiteEntry> Entries);

public sealed class WatchStore
{
    private static readonly TimeSpan SameWatch = TimeSpan.FromHours(12);
    private static readonly JsonSerializerOptions Json = new()
    {
        RespectNullableAnnotations = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly AppLog _log = AppLog.For("Watchlist");
    private readonly Lock _gate = new();
    private readonly string _file;
    private readonly string _listsFile;
    private readonly HashSet<string> _unreadable = [];
    private readonly Dictionary<string, string> _picks;
    private readonly HashSet<string> _dismissed;
    private IReadOnlyList<WatchedEpisode> _history;
    private IReadOnlyDictionary<string, SiteList> _lists;

    public WatchStore(string folder)
    {
        _file = Path.Combine(folder, "watchlist.json");
        _listsFile = Path.Combine(folder, "watchlist-cache.json");
        var saved = Load<Saved>(_file) ?? new Saved([], [], []);
        _history = saved.History;
        _picks = saved.Picks;
        _dismissed = saved.Dismissed;
        _lists = Load<Dictionary<string, SiteList>>(_listsFile) ?? [];
    }

    public IReadOnlyList<WatchedEpisode> History
    {
        get
        {
            lock (_gate)
                return _history;
        }
    }

    public IReadOnlyDictionary<string, SiteList> Lists
    {
        get
        {
            lock (_gate)
                return _lists;
        }
    }

    public IReadOnlyList<WatchedEpisode> Add(IReadOnlyList<WatchedEpisode> episodes)
    {
        if (episodes.Count == 0)
            return [];

        lock (_gate)
        {
            var history = _history.ToList();
            var kept = episodes.Select(episode => Add(history, episode)).ToList();
            _history = [.. history.OrderByDescending(seen => seen.At)];
            Save();

            return kept;
        }
    }

    public void SetOutcome(IReadOnlyList<WatchedEpisode> episodes, string siteId, SyncOutcome outcome)
    {
        if (episodes.Count == 0)
            return;

        lock (_gate)
        {
            _history = [.. _history.Select(seen => episodes.Any(episode => seen.At == episode.At && IsSame(seen, episode))
                ? seen with { Sites = new Dictionary<string, SyncOutcome>(seen.Sites) { [siteId] = outcome } }
                : seen)];
            Save();
        }
    }

    public string? Pick(TitleKey show, string siteId)
    {
        lock (_gate)
            return _picks.GetValueOrDefault(NameOf(show, siteId));
    }

    public void SetPick(TitleKey show, string siteId, string? entryId)
    {
        lock (_gate)
        {
            if (entryId is null)
                _picks.Remove(NameOf(show, siteId));
            else
                _picks[NameOf(show, siteId)] = entryId;

            Save();
        }
    }

    public bool IsDismissed(TitleKey show, string siteId)
    {
        lock (_gate)
            return _dismissed.Contains(NameOf(show, siteId));
    }

    public void Dismiss(TitleKey show, string siteId)
    {
        lock (_gate)
        {
            if (_dismissed.Add(NameOf(show, siteId)))
                Save();
        }
    }

    public void SetList(string siteId, SiteList list)
    {
        lock (_gate)
        {
            _lists = new Dictionary<string, SiteList>(_lists) { [siteId] = list };
            Write(_listsFile, _lists);
        }
    }

    private static string NameOf(TitleKey show, string siteId) => $"{siteId}|{show.Season}|{show.Title}";

    private static bool IsSame(WatchedEpisode one, WatchedEpisode other) => one.Episode == other.Episode && one.Key == other.Key;

    private static Dictionary<string, string> Merge(IReadOnlyDictionary<string, string> first, IReadOnlyDictionary<string, string> second)
    {
        var merged = new Dictionary<string, string>(first);

        foreach (var (key, value) in second)
            merged.TryAdd(key, value);

        return merged;
    }

    private static WatchedEpisode Add(List<WatchedEpisode> history, WatchedEpisode episode)
    {
        var index = history.FindIndex(seen => (episode.At - seen.At).Duration() <= SameWatch && IsSame(seen, episode));

        if (index < 0)
        {
            history.Insert(0, episode);
            return episode;
        }

        var existing = history[index];

        return history[index] = existing with
        {
            Ids = Merge(existing.Ids, episode.Ids),
            IsAnime = existing.IsAnime || episode.IsAnime,
            PosterUrl = existing.PosterUrl ?? episode.PosterUrl,
            EpisodeTitle = existing.EpisodeTitle ?? episode.EpisodeTitle,
            Source = existing.Source.Length > 0 ? existing.Source : episode.Source
        };
    }

    private void Save() => Write(_file, new Saved([.. _history], _picks, _dismissed));

    private void Write<T>(string file, T value)
    {
        if (_unreadable.Contains(file))
            return;

        try
        {
            var fresh = file + ".new";

            using (var stream = File.Create(fresh))
            {
                JsonSerializer.Serialize(stream, value, Json);
                stream.Flush(flushToDisk: true);
            }

            File.Move(fresh, file, overwrite: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _log.Error($"Couldn't save {Path.GetFileName(file)}.", exception);
        }
    }

    private T? Load<T>(string file) where T : class
    {
        if (!File.Exists(file))
            return null;

        try
        {
            try
            {
                return JsonSerializer.Deserialize<T>(ReadPatiently(file), Json);
            }
            catch (JsonException exception)
            {
                File.Move(file, file + ".broken", overwrite: true);
                _log.Error($"{Path.GetFileName(file)} is damaged; Aura keeps it as {Path.GetFileName(file)}.broken and starts a new one.", exception);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _unreadable.Add(file);
            _log.Error($"Couldn't read {Path.GetFileName(file)}; Aura doesn't save to it until the next start.", exception);
        }

        return null;
    }

    private static string ReadPatiently(string file)
    {
        for (var tries = 1; ; tries++)
        {
            try
            {
                return File.ReadAllText(file);
            }
            catch (IOException) when (tries < 4)
            {
                Thread.Sleep(50);
            }
        }
    }

    private sealed record Saved(List<WatchedEpisode> History, Dictionary<string, string> Picks, HashSet<string> Dismissed);
}
