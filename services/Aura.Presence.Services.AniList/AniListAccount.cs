using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Aura.Presence.Services.AniList;

public sealed class AniListException(string message, int status) : Exception(message)
{
    public int Status => status;

    public bool Unauthorized => status is 401 || Message.Contains("token", StringComparison.OrdinalIgnoreCase);

    public bool Transient => status is 408 or 429 or >= 500;
}

public sealed record AniListEntry(int MediaId, string Title, int? Episodes, int? Progress, string? Status);

public sealed record AniListListed(AniListEntry Entry, int? MalId, string? Romaji, string? English, string? Format, int? Year, string? Cover, DateTimeOffset? ChangedAt, DateOnly? FinishedOn = null)
{
    public AniListListed With(int? progress, string? status) => this with { Entry = Entry with { Progress = progress, Status = status }, ChangedAt = DateTimeOffset.UtcNow };
}

public sealed record AniListActivity(int Id, int MediaId, string Status, string? Progress, DateTimeOffset At);

public sealed class AniListAccount(HttpClient http, string token)
{
    private const int MostRefusals = 3;
    private const int PagesAMinute = 20;

    private const string ListedFields = "id idMal format episodes seasonYear title { romaji english } coverImage { large }";

    private const string ListQuery = $$"""
        query ($userId: Int, $chunk: Int) {
          MediaListCollection(userId: $userId, type: ANIME, chunk: $chunk, perChunk: 500) {
            hasNextChunk
            lists { entries { progress status updatedAt completedAt { year month day } media { {{ListedFields}} } } }
          }
        }
        """;

    private const string ListedSearchQuery = $$"""
        query ($search: String) {
          Page(perPage: 10) { media(search: $search, type: ANIME) { {{ListedFields}} mediaListEntry { progress status updatedAt } } }
        }
        """;

    private const string ListedQuery = $$"""
        query ($id: Int) {
          Media(id: $id, type: ANIME) { {{ListedFields}} mediaListEntry { progress status updatedAt } }
        }
        """;

    private const string ActivitiesQuery = """
        query ($userId: Int, $before: Int, $after: Int) {
          Page(perPage: 50) {
            pageInfo { hasNextPage }
            activities(userId: $userId, type: ANIME_LIST, sort: ID_DESC, createdAt_lesser: $before, createdAt_greater: $after) {
              ... on ListActivity { id status progress createdAt media { id } }
            }
          }
        }
        """;

    private const string ViewerQuery = "query { Viewer { id name } }";

    private const string MediaQuery = """
        query ($id: Int) {
          Media(id: $id) { id episodes title { romaji english } mediaListEntry { progress status } }
        }
        """;

    private const string SaveMutation = """
        mutation ($mediaId: Int, $progress: Int, $status: MediaListStatus) {
          SaveMediaListEntry(mediaId: $mediaId, progress: $progress, status: $status) { id progress status }
        }
        """;

    public async Task<(int Id, string Name)> ViewerAsync(CancellationToken cancellationToken = default)
    {
        var viewer = (await AniListGraphQl.QueryAsync(http, ViewerQuery, new JsonObject(), token, cancellationToken)).GetProperty("Viewer");

        return (viewer.GetProperty("id").GetInt32(), viewer.GetProperty("name").GetString() ?? "");
    }

    public async Task<AniListEntry?> MediaAsync(int id, CancellationToken cancellationToken = default)
    {
        var data = await AniListGraphQl.QueryAsync(http, MediaQuery, new JsonObject { ["id"] = id }, token, cancellationToken);

        if (data.GetProperty("Media") is not { ValueKind: JsonValueKind.Object } media)
            return null;

        var titles = media.GetProperty("title");
        var entry = media.GetProperty("mediaListEntry");
        var listed = entry.ValueKind is JsonValueKind.Object;

        return new AniListEntry(
            media.GetProperty("id").GetInt32(),
            AniListGraphQl.Text(titles, "english") ?? AniListGraphQl.Text(titles, "romaji") ?? id.ToString(),
            AniListGraphQl.Number(media, "episodes"),
            listed ? AniListGraphQl.Number(entry, "progress") : null,
            listed ? AniListGraphQl.Text(entry, "status") : null);
    }

    public Task SaveProgressAsync(int mediaId, int progress, string status, CancellationToken cancellationToken = default) =>
        AniListGraphQl.QueryAsync(http, SaveMutation,
            new JsonObject { ["mediaId"] = mediaId, ["progress"] = progress, ["status"] = status }, token, cancellationToken);

    public async Task<IReadOnlyList<AniListListed>> ListAsync(int userId, CancellationToken cancellationToken = default)
    {
        var found = new Dictionary<int, AniListListed>();

        for (var chunk = 1; ; chunk++)
        {
            var data = await AniListGraphQl.QueryAsync(http, ListQuery, new JsonObject { ["userId"] = userId, ["chunk"] = chunk }, token, cancellationToken);
            var collection = data.GetProperty("MediaListCollection");

            foreach (var entry in collection.GetProperty("lists").EnumerateArray().SelectMany(list => list.GetProperty("entries").EnumerateArray()))
            {
                var listed = ToListed(entry.GetProperty("media"), entry);
                found.TryAdd(listed.Entry.MediaId, listed);
            }

            if (collection.GetProperty("hasNextChunk").ValueKind is not JsonValueKind.True)
                return [.. found.Values];
        }
    }

    public async Task<IReadOnlyList<AniListListed>> SearchAsync(string text, CancellationToken cancellationToken = default)
    {
        var data = await AniListGraphQl.QueryAsync(http, ListedSearchQuery, new JsonObject { ["search"] = text }, token, cancellationToken);

        return [.. data.GetProperty("Page").GetProperty("media").EnumerateArray().Select(media => ToListed(media, media.GetProperty("mediaListEntry")))];
    }

    public async Task<AniListListed?> FindAsync(int id, CancellationToken cancellationToken = default)
    {
        var data = await AniListGraphQl.QueryAsync(http, ListedQuery, new JsonObject { ["id"] = id }, token, cancellationToken);

        return data.GetProperty("Media") is { ValueKind: JsonValueKind.Object } media ? ToListed(media, media.GetProperty("mediaListEntry")) : null;
    }

    public async Task<(int? Progress, string? Status)> SaveAsync(int mediaId, int? progress, string? status, CancellationToken cancellationToken = default)
    {
        var variables = new JsonObject { ["mediaId"] = mediaId };

        if (progress is { } at)
            variables["progress"] = at;

        if (status is not null)
            variables["status"] = status;

        var saved = (await AniListGraphQl.QueryAsync(http, SaveMutation, variables, token, cancellationToken)).GetProperty("SaveMediaListEntry");

        return (AniListGraphQl.Number(saved, "progress"), AniListGraphQl.Text(saved, "status"));
    }

    public async Task<IReadOnlyList<AniListActivity>> ActivitiesAsync(int userId, DateTimeOffset? since, TimeSpan betweenPages, CancellationToken cancellationToken = default)
    {
        var found = new Dictionary<int, AniListActivity>();
        var before = DateTimeOffset.UtcNow.AddDays(1).ToUnixTimeSeconds();
        var refused = 0;

        while (true)
        {
            JsonElement page;

            try
            {
                var variables = new JsonObject { ["userId"] = userId, ["before"] = before, ["after"] = since?.ToUnixTimeSeconds() ?? 0 };
                page = (await AniListGraphQl.QueryAsync(http, ActivitiesQuery, variables, token, cancellationToken)).GetProperty("Page");
            }
            catch (AniListException exception) when (exception.Status is 429 && refused++ < MostRefusals)
            {
                await Task.Delay(betweenPages * PagesAMinute, cancellationToken);
                continue;
            }

            refused = 0;
            var fresh = page.GetProperty("activities").EnumerateArray().Select(ToActivity).OfType<AniListActivity>().Where(activity => found.TryAdd(activity.Id, activity)).ToList();

            if (fresh.Count == 0 || page.GetProperty("pageInfo").GetProperty("hasNextPage").ValueKind is not JsonValueKind.True)
                return [.. found.Values];

            before = fresh.Min(activity => activity.At).ToUnixTimeSeconds() + 1;
            await Task.Delay(betweenPages, cancellationToken);
        }
    }

    private static AniListActivity? ToActivity(JsonElement activity) =>
        AniListGraphQl.Number(activity, "id") is { } id && AniListGraphQl.Number(activity, "createdAt") is { } at &&
        activity.TryGetProperty("media", out var media) && media.ValueKind is JsonValueKind.Object && AniListGraphQl.Number(media, "id") is { } mediaId
            ? new AniListActivity(id, mediaId, AniListGraphQl.Text(activity, "status") ?? "", AniListGraphQl.Text(activity, "progress"), DateTimeOffset.FromUnixTimeSeconds(at))
            : null;

    private static DateOnly? FinishedIn(JsonElement entry) =>
        entry.TryGetProperty("completedAt", out var date) && date.ValueKind is JsonValueKind.Object &&
        (AniListGraphQl.Number(date, "year"), AniListGraphQl.Number(date, "month"), AniListGraphQl.Number(date, "day")) is ({ } year, { } month, { } day) &&
        DateOnly.TryParseExact($"{year:0000}-{month:00}-{day:00}", "yyyy-MM-dd", out var finished) ? finished : null;

    private static AniListListed ToListed(JsonElement media, JsonElement entry)
    {
        var titles = media.GetProperty("title");
        var id = media.GetProperty("id").GetInt32();
        var (romaji, english) = (AniListGraphQl.Text(titles, "romaji"), AniListGraphQl.Text(titles, "english"));
        var listed = entry.ValueKind is JsonValueKind.Object;

        return new AniListListed(
            new AniListEntry(id, english ?? romaji ?? id.ToString(), AniListGraphQl.Number(media, "episodes"),
                listed ? AniListGraphQl.Number(entry, "progress") : null, listed ? AniListGraphQl.Text(entry, "status") : null),
            AniListGraphQl.Number(media, "idMal"), romaji, english, AniListGraphQl.Text(media, "format"), AniListGraphQl.Number(media, "seasonYear"),
            AniListGraphQl.Text(media.GetProperty("coverImage"), "large"),
            listed && AniListGraphQl.Number(entry, "updatedAt") is > 0 and var at ? DateTimeOffset.FromUnixTimeSeconds(at) : null,
            listed ? FinishedIn(entry) : null);
    }
}

internal static class AniListGraphQl
{
    private static readonly Uri Endpoint = new("https://graphql.anilist.co");

    public static async Task<JsonElement> QueryAsync(HttpClient http, string query, JsonObject variables, string? token,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint);
        request.Content = new StringContent(new JsonObject { ["query"] = query, ["variables"] = variables }.ToJsonString(),
            Encoding.UTF8, "application/json");
        request.Headers.Accept.ParseAdd("application/json");

        if (token is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        using var response = await http.SendAsync(request, cancellationToken);
        var status = (int)response.StatusCode;
        JsonElement root;

        try
        {
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            root = document.RootElement.Clone();
        }
        catch (JsonException)
        {
            throw new AniListException($"AniList answered {status} {response.ReasonPhrase}.", status);
        }

        if (root.TryGetProperty("errors", out var errors) && errors.ValueKind is JsonValueKind.Array && errors.GetArrayLength() > 0)
        {
            var error = errors[0];
            var errorStatus = Number(error, "status") ?? status;

            if (errorStatus is not 404)
                throw new AniListException(Text(error, "message") ?? $"AniList answered {errorStatus}.", errorStatus);
        }
        else if (!response.IsSuccessStatusCode)
        {
            throw new AniListException($"AniList answered {status} {response.ReasonPhrase}.", status);
        }

        return root.TryGetProperty("data", out var data) && data.ValueKind is JsonValueKind.Object
            ? data
            : throw new AniListException("AniList sent no data.", status);
    }

    public static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.String ? value.GetString() : null;

    public static int? Number(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.Number ? value.GetInt32() : null;
}
