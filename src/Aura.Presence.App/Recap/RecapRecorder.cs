using Aura.Presence.Sdk;

namespace Aura.Presence.App.Recap;

public readonly record struct RecapTotals(DateOnly? Since, int Games, TimeSpan Playing, TimeSpan Watching);

public sealed class RecapRecorder : IDisposable
{
    private const int ManyCards = 1000;

    private static readonly TimeSpan SaveEvery = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan Asleep = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan SameSession = TimeSpan.FromMinutes(5);

    private readonly Lock _gate = new();
    private readonly RecapStore _store;
    private readonly TimeProvider _time;
    private readonly Dictionary<int, Running> _running = [];
    private readonly Dictionary<string, (string Plugin, PresenceActivity Activity)> _cards = [];
    private readonly Dictionary<string, NowPlaying> _playing = [];
    private readonly HashSet<string> _pastGames = [];
    private ITimer? _timer;
    private DateTimeOffset _last;
    private DateOnly _day;
    private RecapDay _today;
    private DateOnly? _since;
    private TimeSpan _pastPlaying;
    private TimeSpan _pastWatching;
    private int _frontProcess;
    private string? _frontPlugin;
    private bool _enabled = true;
    private bool _unsaved;

    public RecapRecorder(RecapStore store, TimeProvider? time = null)
    {
        _store = store;
        _time = time ?? TimeProvider.System;
        _last = _time.GetLocalNow();
        _day = DateOnly.FromDateTime(_last.Date);
        _today = store.Load(_day);
    }

    public bool Enabled
    {
        get
        {
            lock (_gate)
                return _enabled;
        }
        set => Change(() => _enabled = value);
    }

    public RecapTotals Totals
    {
        get
        {
            lock (_gate)
            {
                Count();

                return new RecapTotals(_since ?? (IsEmpty(_today) ? null : _day), _pastGames.Union(_today.Games.Select(game => game.Game)).Count(),
                    _pastPlaying + Playing(_today), _pastWatching + Watching(_today));
            }
        }
    }

    public void Start()
    {
        LoadPast();
        _timer = _time.CreateTimer(_ => Save(), null, SaveEvery, SaveEvery);
    }

    public void LoadPast()
    {
        var past = _store.Days.Where(day => day != _day).Select(day => (Day: day, Recap: _store.Load(day))).ToList();

        lock (_gate)
            past.ForEach(day => Remember(day.Day, day.Recap));
    }

    public void GameStarted(int processId, string game, bool hidden, string? pluginId) =>
        Change(() => _running[processId] = new Running(game, hidden, pluginId));

    public void GameClosed(int processId) => Change(() => _running.Remove(processId));

    public void Front(int processId, string? pluginId) => Change(() => (_frontProcess, _frontPlugin) = (processId, pluginId));

    public void Card(string pluginId, string pluginName, PresenceActivity? card) => Change(() =>
    {
        if (card is { Kind: ActivityKind.Playing or ActivityKind.Competing })
            _cards[pluginId] = (pluginName, card);
        else
            _cards.Remove(pluginId);
    });

    public ValueTask SeeAsync(MediaUpdate update)
    {
        Change(() =>
        {
            if (update.Media is { Kind: not MediaKind.Track } media)
                _playing[update.SourceId] = media;
            else
                _playing.Remove(update.SourceId);
        });

        return ValueTask.CompletedTask;
    }

    public void Save()
    {
        lock (_gate)
        {
            Count();

            if (_unsaved)
                _store.Save(_day, _today);

            _unsaved = false;
        }
    }

    public void Delete()
    {
        lock (_gate)
        {
            Count();
            _store.Delete();
            _today = new RecapDay();
            _unsaved = false;
            _since = null;
            _pastGames.Clear();
            _pastPlaying = _pastWatching = TimeSpan.Zero;
        }
    }

    public void Dispose()
    {
        _timer?.Dispose();
        Save();
        Enabled = false;
    }

    private void Change(Action change)
    {
        lock (_gate)
        {
            Count();
            change();
        }
    }

    private void Count()
    {
        var from = _last;
        var now = _last = _time.GetLocalNow();

        if (!_enabled || now <= from || now - from > Asleep)
            return;

        var midnight = new DateTimeOffset(now.Date, now.Offset);

        if (from < midnight)
            Add(from, midnight);

        Add(from < midnight ? midnight : from, now);
    }

    private void Add(DateTimeOffset from, DateTimeOffset to)
    {
        var time = to - from;

        if (time <= TimeSpan.Zero)
            return;

        OpenDay(DateOnly.FromDateTime(from.Date));
        var continued = from.TimeOfDay == TimeSpan.Zero;

        foreach (var (name, hidden, front, cards) in Games())
        {
            var game = _today.Games.FindLast(game => game.Game == name && from - game.End <= SameSession);

            if (game is null)
                _today.Games.Add(game = new PlayedGame(name, from) { Continued = continued });

            game.End = to;
            game.Open += time;
            game.Hidden |= hidden;

            if (front)
                game.Front += time;

            foreach (var card in cards)
                Show(game.Cards, card, time);

            _unsaved = true;
        }

        foreach (var (source, media) in _playing.Where(playing => playing.Value.State == PlaybackState.Playing))
        {
            var video = _today.Shows.FindLast(video => (video.Title, video.Season, video.Episode, video.Source) == (media.Title, media.Season, media.Episode, source) &&
                                                       from - video.End <= SameSession);

            if (video is null)
                _today.Shows.Add(video = new WatchedVideo(media.Title, media.Season, media.Episode, media.Kind, source, from) { Continued = continued });

            video.End = to;
            video.Played += time;
            video.EpisodeTitle = media.EpisodeTitle ?? video.EpisodeTitle;
            video.Year = media.Year ?? video.Year;
            video.IsAnime |= media.IsAnime;
            video.PosterUrl = media.PosterUrl ?? video.PosterUrl;
            video.Duration = media.Duration ?? video.Duration;
            video.Genres = media.Genres.Count > 0 ? media.Genres : video.Genres;

            foreach (var (key, id) in media.Ids)
                video.Ids[key] = id;

            _unsaved = true;
        }
    }

    private void OpenDay(DateOnly day)
    {
        if (day == _day)
            return;

        if (_unsaved)
            _store.Save(_day, _today);

        Remember(_day, _today);
        _unsaved = false;
        _day = day;
        _today = _store.Load(day);
    }

    private void Remember(DateOnly day, RecapDay recap)
    {
        if (IsEmpty(recap))
            return;

        _since = _since < day ? _since : day;
        _pastGames.UnionWith(recap.Games.Select(game => game.Game));
        _pastPlaying += Playing(recap);
        _pastWatching += Watching(recap);
    }

    private IEnumerable<(string Name, bool Hidden, bool Front, IEnumerable<PresenceActivity> Cards)> Games()
    {
        var known = _running.Values.Select(game => game.PluginId).ToHashSet();

        return _running.Select(process => (process.Value.Name, process.Value.Hidden, process.Value.PluginId, Front: process.Key == _frontProcess))
            .Concat(_cards.Where(card => !known.Contains(card.Key)).Select(card => (Name: card.Value.Plugin, Hidden: false, PluginId: (string?)card.Key, Front: false)))
            .GroupBy(game => game.Name)
            .Select(game => (game.Key, game.Any(one => one.Hidden), game.Any(one => one.Front || one.PluginId is not null && one.PluginId == _frontPlugin),
                game.Select(one => one.PluginId).OfType<string>().Distinct().Where(_cards.ContainsKey).Select(plugin => _cards[plugin].Activity)));
    }

    private static void Show(List<ShownCard> cards, PresenceActivity activity, TimeSpan time)
    {
        var card = new ShownCard(activity.Name, activity.Details, activity.State, activity.LargeImage, activity.SmallImage, activity.Party);
        var index = IndexOf(cards, card);

        if (index < 0 && cards.Count >= ManyCards)
        {
            card = cards.Count < 2 * ManyCards ? card with { State = null } : new ShownCard(activity.Name, null, null, null, null, null);
            index = IndexOf(cards, card);
        }

        if (index < 0)
            cards.Add(card with { Shown = time });
        else
            cards[index] = cards[index] with { Shown = cards[index].Shown + time };
    }

    private static int IndexOf(List<ShownCard> cards, ShownCard card) => cards.FindIndex(shown => shown with { Shown = TimeSpan.Zero } == card);

    private static bool IsEmpty(RecapDay day) => day.Games.Count == 0 && day.Shows.Count == 0;

    private static TimeSpan Playing(RecapDay day) => Sum(day.Games.Select(game => game.Open));

    private static TimeSpan Watching(RecapDay day) => Sum(day.Shows.Select(show => show.Played));

    private static TimeSpan Sum(IEnumerable<TimeSpan> times) => times.Aggregate(TimeSpan.Zero, (sum, time) => sum + time);

    private sealed record Running(string Name, bool Hidden, string? PluginId);
}
