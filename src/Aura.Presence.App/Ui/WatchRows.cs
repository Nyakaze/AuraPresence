using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows.Media.Imaging;
using Aura.Presence.App.Watchlist;
using Aura.Presence.Sdk;

namespace Aura.Presence.App.Ui;

public sealed record SiteMark(string Name, object? Icon, bool Bad, string Tip);

public enum WatchView
{
    Covers,
    Lines,
    Large
}

public sealed record WatchContext(IReadOnlyList<Show> Shows, MediaUpdate? Playing, Func<Show, AirInfo?> AirOf,
    Func<Show, WatchedEpisode?, IReadOnlyList<SiteMark>> MarksOf, Func<string, string> NameOf, DateTimeOffset Now)
{
    public IReadOnlyList<(string Id, string Name, object? Icon)> Sites { get; init; } = [];

    public IReadOnlyList<SeenBefore> Past { get; init; } = [];

    public bool SeasonOnTop { get; init; }

    public WatchView View { get; init; }

    public string SiteName(string siteId) => Sites.FirstOrDefault(site => site.Id == siteId).Name ?? siteId;
}

public abstract class WatchItem : Observable
{
    public abstract string Id { get; }

    public virtual void Take(WatchItem fresh)
    {
    }
}

public sealed class GroupHeader(string title, string hint) : WatchItem
{
    public override string Id => $"group:{title}";

    public string Title => title;

    public string Hint => hint;
}

public sealed class EmptyNote(string title, string text) : WatchItem
{
    public override string Id => $"empty:{title}";

    public string Title => title;

    public string Text => text;
}

public sealed class PageEnd : WatchItem
{
    public override string Id => "end";
}

public abstract class ListRow : WatchItem
{
    private bool _isFirst;
    private bool _isLast;
    private IReadOnlyList<SiteMark> _marks = [];

    public bool IsFirst
    {
        get => _isFirst;
        set => Set(ref _isFirst, value);
    }

    public bool IsLast
    {
        get => _isLast;
        set => Set(ref _isLast, value);
    }

    public required IReadOnlyList<SiteMark> Marks
    {
        get => _marks;
        set
        {
            if (!_marks.SequenceEqual(value))
                Set(ref _marks, value);
        }
    }

    public override void Take(WatchItem fresh)
    {
        var row = (ListRow)fresh;
        IsFirst = row.IsFirst;
        IsLast = row.IsLast;
        Marks = row.Marks;
    }
}

public sealed record ShowLook(string Title, string Sub, string? PosterUrl, double Aired, double Watched, string? Count, string When, string Detail,
    string? NextText, string? NextTip, string? Soon)
{
    public string Letter => Posters.Letter(Title);

    public BitmapImage? Poster => Posters.Of(PosterUrl);

    public BitmapImage? Cover => Posters.Of(PosterUrl, Posters.CoverWidth);

    public string ShortSub => Sub == "Season 1" || Title.Contains(Sub, StringComparison.OrdinalIgnoreCase) ? "" : Sub;

    public string ShortDetail => Detail == WatchRows.UpToDate ? "Up to date" : Detail.Replace(" episodes ", " ").Replace(" episode ", " ");

    public bool IsComing => Soon is not null;

    public string Brief => Soon ?? (Detail is "" or WatchRows.Finished ? Sub : ShortDetail);

    public string Tip => $"{Title}\n{Sub}{(Count is null ? "" : $" · {Count}")}";
}

public class ShowRow(Show show, ShowLook look) : ListRow
{
    private ShowLook _look = look;

    public override string Id { get; } = show.Sites.Count > 0 ? string.Join('|', show.Sites.Select(site => $"{site.Key}:{site.Value.Id}")) : $"{show.Kind}:{show.Key}";

    public Show Show { get; private set; } = show;

    public EpisodeRef? Next { get; set; }

    public ShowLook Look
    {
        get => _look;
        private set => Set(ref _look, value);
    }

    public override void Take(WatchItem fresh)
    {
        base.Take(fresh);
        var row = (ShowRow)fresh;
        Show = row.Show;
        Next = row.Next;
        Look = row.Look;
    }
}

public sealed class SlimRow(Show show, ShowLook look) : ShowRow(show, look)
{
    public override string Id => $"slim:{base.Id}";
}

public sealed class CoverRow(string id, IReadOnlyList<ShowRow> covers) : WatchItem
{
    public const int Columns = 8;

    private IReadOnlyList<ShowRow> _covers = covers;

    public override string Id => $"covers:{id}";

    public IReadOnlyList<ShowRow> Covers
    {
        get => _covers;
        private set => Set(ref _covers, value);
    }

    public override void Take(WatchItem fresh)
    {
        var wanted = ((CoverRow)fresh).Covers;

        if (!Covers.Select(cover => cover.Id).SequenceEqual(wanted.Select(cover => cover.Id)))
        {
            Covers = wanted;
            return;
        }

        foreach (var (cover, change) in Covers.Zip(wanted))
            cover.Take(change);
    }
}

public sealed record HistoryLook(string Title, string Sub, string? Problem, string? PosterUrl, string Time, string Source)
{
    public string Letter => Posters.Letter(Title);

    public BitmapImage? Poster => Posters.Of(PosterUrl);
}

public sealed class HistoryRow(string id, Show show, HistoryLook look) : ListRow
{
    private HistoryLook _look = look;

    public override string Id => id;

    public Show Show { get; private set; } = show;

    public HistoryLook Look
    {
        get => _look;
        private set => Set(ref _look, value);
    }

    public override void Take(WatchItem fresh)
    {
        base.Take(fresh);
        Show = ((HistoryRow)fresh).Show;
        Look = ((HistoryRow)fresh).Look;
    }
}

public static class WatchRows
{
    public const string Finished = "Finished";

    public const string UpToDate = "You're up to date";

    public static IReadOnlyList<WatchItem> Shows(WatchContext context, WatchStatus filter, string query)
    {
        query = query.Trim();

        if (query.Length > 0)
            return Group("Search results", "", context.Shows.Where(show => Matches(show, query)).OrderBy(show => show.Title, StringComparer.CurrentCultureIgnoreCase), context) is { Count: > 0 } found
                ? found : [new EmptyNote("Nothing matches your search", "The search looks through every status.")];

        var past = context.Past.ToLookup(seen => seen.Show, ReferenceEqualityComparer.Instance);
        var shows = context.Shows.Where(show => show.Status == filter).OrderByDescending(show => LastTouched(show, past[show])).ToList();
        List<WatchItem> items;

        if (filter == WatchStatus.Watching)
        {
            var current = AnimeSeason.Of(context.Now);
            var rest = shows.Select(show => (Show: show, Air: context.AirOf(show)))
                .Select(show => (show.Show, Place: PlaceOf(show.Show, show.Air))).ToList();
            IEnumerable<Show> In(Place place) => rest.Where(show => show.Place == place).Select(show => show.Show);
            items =
            [
                .. Group("Current Anime Season", $"{current} · Last watched first", In(Place.Season), context),
                .. Group("Still airing", "Last watched first", In(Place.Airing), context),
                .. Group("All episodes out", "Last watched first", In(Place.Out), context),
                .. Group("Coming later", "Nothing to watch until then", In(Place.Later), context)
            ];

            Place PlaceOf(Show show, AirInfo? air)
            {
                var left = ShowProgress.Of(show, air).Left;

                return context.SeasonOnTop && show.IsAnime && air?.Season == current ? Place.Season
                    : air?.IsRunning(left) == true ? Place.Airing
                    : air?.NextAt is not null && left == 0 ? Place.Later : Place.Out;
            }
        }
        else
        {
            items = [.. Group(filter.ToString(), "", shows, context)];
        }

        return items.Count > 0 ? items : [new EmptyNote($"Nothing in {filter}", filter == WatchStatus.Watching
            ? "What you watch from now on shows up here."
            : "Change a show's status on its page to move it here.")];
    }

    public static IReadOnlyList<WatchItem> History(WatchContext context, IReadOnlyList<WatchedEpisode> history, string query, int most = int.MaxValue)
    {
        query = query.Trim();
        var shows = context.Shows.SelectMany(show => show.History.Select(episode => (episode, show))).DistinctBy(seen => seen.episode, ReferenceEqualityComparer.Instance)
            .ToDictionary<(WatchedEpisode Episode, Show Show), WatchedEpisode, Show>(seen => seen.Episode, seen => seen.Show, ReferenceEqualityComparer.Instance);
        var items = new List<WatchItem>();
        var seenByAura = history.Where(shows.ContainsKey)
            .Where(episode => Matches(shows[episode], query) || episode.Title.Contains(query, StringComparison.CurrentCultureIgnoreCase))
            .Select(episode => (episode.At, Row: (Func<HistoryRow>)(() => HistoryRowOf(shows[episode], episode, context))));
        var before = context.Past.Where(seen => Matches(seen.Show, query)).Select(seen => (seen.At, Row: (Func<HistoryRow>)(() => HistoryRowOf(seen, context))));

        foreach (var day in seenByAura.Concat(before).OrderByDescending(seen => seen.At).Take(most).GroupBy(seen => seen.At.LocalDateTime.Date))
        {
            items.Add(new GroupHeader(Day(day.Key, context.Now, "dddd, MMMM d"), ""));
            items.AddRange(Card(day.Select(seen => seen.Row())));
        }

        return items.Count > 0 ? items : [query.Length > 0
            ? new EmptyNote("Nothing matches your search", "The search looks through everything you watched.")
            : new EmptyNote("Nothing watched yet", "What you watch from now on shows up here.")];
    }

    public static void Show(ObservableCollection<WatchItem> items, IReadOnlyList<WatchItem> wanted)
    {
        var staying = wanted.Select(item => item.Id).ToHashSet();

        for (var i = items.Count - 1; i >= 0; i--)
        {
            if (!staying.Contains(items[i].Id))
                items.RemoveAt(i);
        }

        for (var at = 0; at < wanted.Count; at++)
        {
            var known = at;

            while (known < items.Count && items[known].Id != wanted[at].Id)
                known++;

            if (known >= items.Count)
            {
                items.Insert(at, wanted[at]);
                continue;
            }

            if (known != at)
                items.Move(known, at);

            items[at].Take(wanted[at]);
        }

        while (items.Count > wanted.Count)
            items.RemoveAt(items.Count - 1);
    }

    public static string SeasonOf(Show show, int? season) =>
        show.Kind == MediaKind.Movie ? "Movie" : (season ?? (show.IsAnime ? show.Key.Season : null)) is { } number ? $"Season {number}" : "TV show";

    public static string LastWatched(Show show, Func<string, string> nameOf, DateTimeOffset now) =>
        show.History.FirstOrDefault() is { } last ? $"{Day(last.At.LocalDateTime.Date, now, "MMM d")}{Where(last.Source, nameOf)}" : "";

    public static string Where(string source, Func<string, string> nameOf) => source switch
    {
        "" => "",
        WatchlistService.ByHand => ", by hand",
        _ => $" in {nameOf(source)}"
    };

    public static string Behind(Show show, ShowProgress progress, AirInfo? air)
    {
        if (show.Kind == MediaKind.Movie)
            return "";

        if (show.Status == WatchStatus.Completed)
            return Finished;

        if (progress.Left > 0)
            return $"{Episodes(progress.Left)} to watch";

        if (air?.Aired > 0)
            return UpToDate;

        return progress.Total - progress.At is > 0 and var left ? progress.At == 0 ? Episodes(left) : $"{Episodes(left)} left" : "";
    }

    public static string Coming(Show show, AirInfo air, DateTimeOffset now) =>
        air is not { Next: { } next, NextAt: { } at } ? ""
        : !show.IsAnime && next is { Season: { } season, Number: 1 } ? $"Season {season} {WhenText.Of(at, now)}"
        : $"Episode {next.Number} {WhenText.Of(at, now)}";

    private static string? Soon(Show show, AirInfo? air, DateTimeOffset now) =>
        air is not { Next: { } next, NextAt: { } at } ? null
        : !show.IsAnime && next is { Season: { } season, Number: 1 } ? $"S{season} · {WhenText.Short(at, now)}"
        : $"Ep {next.Number} · {WhenText.Short(at, now)}";

    public static string Episodes(int count) => count == 1 ? "1 episode" : $"{count} episodes";

    public static EpisodeRef? NextToMark(Show show, ShowProgress progress, AirInfo? air) =>
        progress.NextToWatch is { } next && show.Status != WatchStatus.Completed && (progress.Left > 0 || (air?.Aired ?? 0) == 0) ? next : null;

    public static (double Aired, double Watched) Filled(ShowProgress progress)
    {
        var size = (double)Math.Max(progress.Total ?? 0, Math.Max(progress.Aired, progress.At));

        return size == 0 ? (0, 0) : (progress.Aired / size, progress.At / size);
    }

    public static string Day(DateTime day, DateTimeOffset now, string format) => (now.LocalDateTime.Date - day).Days switch
    {
        0 => "Today",
        1 => "Yesterday",
        _ => day.ToString(day.Year == now.LocalDateTime.Year ? format : $"{format}, yyyy", CultureInfo.InvariantCulture)
    };

    private enum Place
    {
        Season,
        Airing,
        Out,
        Later
    }

    private static bool Matches(Show show, string query) =>
        show.Title.Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
        show.Sites.Values.Any(entry => entry.OtherTitles.Prepend(entry.Title).Any(title => title.Contains(query, StringComparison.CurrentCultureIgnoreCase)));

    private static DateTimeOffset LastTouched(Show show, IEnumerable<SeenBefore> past)
    {
        var seen = show.History.Select(episode => (Season: show.IsAnime ? null : episode.Season, Number: episode.Episode, episode.At))
            .Concat(past.Select(watch => (watch.Season, Number: watch.To, watch.At))).ToList();
        var newestHasDate = seen.Any(watch => watch.Number is null || show.LastWatched is not { } last ||
            (watch.Season ?? 1, watch.Number.Value).CompareTo((last.Season ?? 1, last.Number)) >= 0);

        return seen.Select(watch => (DateTimeOffset?)watch.At).Append(newestHasDate ? null : show.Sites.Values.Max(entry => entry.ChangedAt)).Max() ?? DateTimeOffset.MinValue;
    }

    private static List<WatchItem> Group(string title, string hint, IEnumerable<Show> shows, WatchContext context)
    {
        var rows = shows.Select(show => ShowRowOf(show, context)).ToList();

        return rows.Count == 0 ? []
            : context.View == WatchView.Covers ? [new GroupHeader(title, hint), .. rows.Chunk(CoverRow.Columns).Select((covers, index) => new CoverRow($"{title}:{index}", covers))]
            : [new GroupHeader(title, hint), .. Card(rows)];
    }

    public static List<ListRow> Card(IEnumerable<ListRow> rows)
    {
        var card = rows.ToList();

        if (card.Count > 0)
        {
            card[0].IsFirst = true;
            card[^1].IsLast = true;
        }

        return card;
    }

    private static ShowRow ShowRowOf(Show show, WatchContext context)
    {
        var air = context.AirOf(show);
        var progress = ShowProgress.Of(show, air);
        var (aired, watched) = Filled(progress);
        var next = NextToMark(show, progress, air);
        var marks = context.MarksOf(show, null);
        var when = air?.NextAt is not null ? Coming(show, air, context.Now) : LastWatched(show, context.NameOf, context.Now);

        if (context.View == WatchView.Large && when.Length == 0 && show.Sites.Count > 0 && marks.FirstOrDefault(mark => !mark.Bad) is { } site)
            when = $"From your {site.Name}";

        var look = new ShowLook(show.Title, SeasonOf(show, progress.Season), Posters.UrlOf(show), aired, watched,
            show.Kind == MediaKind.Movie ? null : $"{progress.At} / {progress.Total?.ToString(CultureInfo.InvariantCulture) ?? "?"}",
            when, Behind(show, progress, air), next is null ? null : $"Ep {next.Number}", next is null ? null : $"Mark episode {next.Number} of {show.Title} as watched",
            Soon(show, air, context.Now));

        return context.View == WatchView.Lines
            ? new SlimRow(show, look) { Marks = [.. marks.Where(mark => mark.Bad)], Next = next }
            : new ShowRow(show, look) { Marks = marks, Next = next };
    }

    private static HistoryRow HistoryRowOf(Show show, WatchedEpisode episode, WatchContext context)
    {
        var marks = context.MarksOf(show, episode);
        var season = SeasonOf(show, show.IsAnime ? null : episode.Season);

        return new HistoryRow($"{episode.At.Ticks}:{episode.Key}:{episode.Episode}", show, new HistoryLook(
            show.Title,
            episode.Episode is { } number ? $"{season} · Episode {number}" : season,
            marks.Where(mark => mark.Bad).Select(mark => mark.Name).ToList() is { Count: > 0 } missing ? $" · Not on {string.Join(" and ", missing)}" : null,
            Posters.UrlOf(show),
            episode.At.LocalDateTime.ToString("HH:mm", CultureInfo.InvariantCulture),
            episode.Source == WatchlistService.ByHand ? WatchlistService.ByHand : context.NameOf(episode.Source)))
        {
            Marks = marks
        };
    }

    private static HistoryRow HistoryRowOf(SeenBefore seen, WatchContext context)
    {
        var show = seen.Show;
        var season = SeasonOf(show, seen.Season);
        var what = seen.From is { } from ? seen.To > from ? $"Episodes {from}–{seen.To}" : $"Episode {from}"
            : show.Kind == MediaKind.Movie ? null : show.Episodes is { } total ? $"{Finished}, {Episodes(total)}" : Finished;

        return new HistoryRow($"{seen.SiteId}:{show.Sites[seen.SiteId].Id}:{seen.At.Ticks}:{seen.Season}:{seen.From}", show, new HistoryLook(
            show.Title,
            what is null ? season : $"{season} · {what}",
            null,
            Posters.UrlOf(show),
            seen.DayOnly ? "" : seen.At.LocalDateTime.ToString("HH:mm", CultureInfo.InvariantCulture),
            context.SiteName(seen.SiteId)))
        {
            Marks = []
        };
    }
}

public static class Posters
{
    public const int RowWidth = 88;

    public const int CoverWidth = 160;

    public const int PageWidth = 224;

    private const int MaxKept = 250;

    private static readonly Dictionary<(string, int), BitmapImage> Known = [];

    public static string? UrlOf(Show show) =>
        !show.IsAnime && show.Ids.GetValueOrDefault(MediaIdKeys.Imdb) is ['t', 't', ..] imdb ? $"https://images.metahub.space/poster/small/{imdb}/img" : show.PosterUrl;

    public static string Letter(string title)
    {
        var name = title.StartsWith("The ", StringComparison.OrdinalIgnoreCase) ? title[4..] : title.StartsWith("A ", StringComparison.OrdinalIgnoreCase) ? title[2..] : title;

        return name.FirstOrDefault(char.IsLetterOrDigit) is var letter and not '\0' ? char.ToUpperInvariant(letter).ToString() : "?";
    }

    public static BitmapImage? Of(string? url, int width = RowWidth)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            return null;

        if (Known.TryGetValue((url, width), out var known))
            return known;

        if (Known.Count >= MaxKept)
            Known.Clear();

        var image = new BitmapImage();
        image.BeginInit();
        image.CreateOptions = BitmapCreateOptions.IgnoreImageCache;
        image.DecodePixelWidth = width;
        image.UriSource = uri;
        image.EndInit();
        image.DownloadFailed += (_, _) => Known.Remove((url, width));

        return Known[(url, width)] = image;
    }
}
