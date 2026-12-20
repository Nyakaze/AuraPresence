using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Aura.Presence.Services.AniList;

public enum AniListMediaType
{
    Anime,
    Manga
}

public sealed record AniListMedia(
    int Id,
    AniListMediaType Type,
    string? Romaji,
    string? English,
    string? CoverImageUrl = null,
    string? Format = null)
{
    public Uri Url => new($"https://anilist.co/{Type.ToString().ToLowerInvariant()}/{Id}");

    public string DisplayTitle => English ?? Romaji ?? Id.ToString();

    public bool IsMovie => Format == "MOVIE";
}

public sealed record AniListAiring(int Id, int? MalId, string? Status, int? Episodes, int? NextEpisode, DateTimeOffset? NextAt,
    string? Season, int? SeasonYear);

public sealed class AniListClient : IDisposable
{
    private const int PageSize = 50;

    private const string AiringFields = "id idMal status episodes season seasonYear nextAiringEpisode { episode airingAt }";

    private const string MediaFields = "id type format title { romaji english } coverImage { large }";

    private const string SearchQuery = $$"""
        query ($search: String, $type: MediaType) {
          Media(search: $search, type: $type) { {{MediaFields}} }
        }
        """;

    private const string AnimeSearchQuery = $$"""
        query ($search: String) {
          Page(perPage: 10) { media(search: $search, type: ANIME) { {{MediaFields}} } }
        }
        """;

    private const string MalIdQuery = $$"""
        query ($idMal: Int) {
          Media(idMal: $idMal, type: ANIME) { {{MediaFields}} }
        }
        """;

    private static readonly TimeSpan CacheLifetime = TimeSpan.FromHours(6);

    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly ConcurrentDictionary<string, (AniListMedia? Media, DateTimeOffset Expires)> _cache =
        new(StringComparer.OrdinalIgnoreCase);

    public AniListClient(HttpClient? http = null)
    {
        _ownsHttp = http is null;
        _http = http ?? new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
    }

    public static Uri SearchUrl(string title) =>
        new($"https://anilist.co/search/anime?search={Uri.EscapeDataString(title)}");

    public Task<AniListMedia?> FindAsync(string title, CancellationToken cancellationToken = default) =>
        FindAsync(title, title, cancellationToken);

    public async Task<AniListMedia?> FindAsync(string search, string requiredTitle,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(search))
            return null;

        var cacheKey = $"{search}\n{requiredTitle}";

        if (_cache.TryGetValue(cacheKey, out var cached) && cached.Expires > DateTimeOffset.UtcNow)
            return cached.Media;

        var media = await SearchAsync(search, requiredTitle, AniListMediaType.Anime, cancellationToken) ??
                    await SearchAsync(search, requiredTitle, AniListMediaType.Manga, cancellationToken);

        _cache[cacheKey] = (media, DateTimeOffset.UtcNow + CacheLifetime);

        return media;
    }

    public async Task<AniListMedia?> FindAnimeAsync(string search, Func<AniListMedia, bool> accepts,
        CancellationToken cancellationToken = default)
    {
        var data = await AniListGraphQl.QueryAsync(_http, AnimeSearchQuery, new JsonObject { ["search"] = search }, null,
            cancellationToken);

        return data.GetProperty("Page").GetProperty("media").EnumerateArray().Select(ToMedia).FirstOrDefault(accepts);
    }

    public async Task<AniListMedia?> FindByMalIdAsync(int malId, CancellationToken cancellationToken = default)
    {
        var data = await AniListGraphQl.QueryAsync(_http, MalIdQuery, new JsonObject { ["idMal"] = malId }, null,
            cancellationToken);

        return data.GetProperty("Media") is { ValueKind: JsonValueKind.Object } media ? ToMedia(media) : null;
    }

    public async Task<IReadOnlyList<AniListAiring>> AiringAsync(IReadOnlyCollection<int> aniListIds, IReadOnlyCollection<int> malIds,
        CancellationToken cancellationToken = default)
    {
        var found = new List<AniListAiring>();

        foreach (var (filter, ids) in new[] { ("id_in", aniListIds), ("idMal_in", malIds) })
        {
            foreach (var page in ids.Chunk(PageSize))
            {
                var query = $"query ($ids: [Int]) {{ Page(perPage: {PageSize}) {{ media({filter}: $ids, type: ANIME) {{ {AiringFields} }} }} }}";
                var variables = new JsonObject { ["ids"] = new JsonArray([.. page.Select(id => JsonValue.Create(id))]) };
                var data = await AniListGraphQl.QueryAsync(_http, query, variables, null, cancellationToken);
                found.AddRange(data.GetProperty("Page").GetProperty("media").EnumerateArray().Select(ToAiring));
            }
        }

        return found;
    }

    public void Dispose()
    {
        if (_ownsHttp)
            _http.Dispose();
    }

    public static bool TitlesMatch(string searched, string? romaji, string? english) =>
        Overlaps(searched, romaji) || Overlaps(searched, english);

    private static AniListAiring ToAiring(JsonElement media)
    {
        var next = media.GetProperty("nextAiringEpisode");
        var airs = next.ValueKind is JsonValueKind.Object;

        return new AniListAiring(
            media.GetProperty("id").GetInt32(),
            AniListGraphQl.Number(media, "idMal"),
            AniListGraphQl.Text(media, "status"),
            AniListGraphQl.Number(media, "episodes"),
            airs ? AniListGraphQl.Number(next, "episode") : null,
            airs ? DateTimeOffset.FromUnixTimeSeconds(next.GetProperty("airingAt").GetInt64()) : null,
            AniListGraphQl.Text(media, "season"),
            AniListGraphQl.Number(media, "seasonYear"));
    }

    private async Task<AniListMedia?> SearchAsync(string search, string requiredTitle, AniListMediaType type,
        CancellationToken cancellationToken)
    {
        try
        {
            var data = await AniListGraphQl.QueryAsync(_http, SearchQuery,
                new JsonObject { ["search"] = search, ["type"] = type.ToString().ToUpperInvariant() }, null, cancellationToken);

            return data.GetProperty("Media") is { ValueKind: JsonValueKind.Object } found && ToMedia(found) is var media &&
                   TitlesMatch(requiredTitle, media.Romaji, media.English)
                ? media
                : null;
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException
                                              or AniListException or KeyNotFoundException or InvalidOperationException)
        {
            if (cancellationToken.IsCancellationRequested)
                throw;

            return null;
        }
    }

    private static AniListMedia ToMedia(JsonElement media)
    {
        var titles = media.GetProperty("title");

        return new AniListMedia(
            media.GetProperty("id").GetInt32(),
            Enum.Parse<AniListMediaType>(media.GetProperty("type").GetString() ?? nameof(AniListMediaType.Anime), ignoreCase: true),
            AniListGraphQl.Text(titles, "romaji"),
            AniListGraphQl.Text(titles, "english"),
            media.TryGetProperty("coverImage", out var cover) && cover.ValueKind is JsonValueKind.Object
                ? AniListGraphQl.Text(cover, "large")
                : null,
            AniListGraphQl.Text(media, "format"));
    }

    private static bool Overlaps(string searched, string? candidate)
    {
        var mine = LettersAndDigits(searched);
        var theirs = LettersAndDigits(candidate);

        return mine.Length > 0 && theirs.Length > 0 &&
               (mine.Contains(theirs, StringComparison.Ordinal) || theirs.Contains(mine, StringComparison.Ordinal));
    }

    private static string LettersAndDigits(string? title) =>
        string.Concat((title ?? "").Where(char.IsLetterOrDigit)).ToLowerInvariant();
}
