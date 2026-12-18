using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using VideoGamesBacklogBackend.Common.Configuration;
using VideoGamesBacklogBackend.Common.Helpers;
using VideoGamesBacklogBackend.DTOs.Steam;

namespace VideoGamesBacklogBackend.Services.Steam;

public sealed class SteamClient(
    HttpClient httpClient,
    IOptions<SteamSettings> steamSettings,
    ILogger<SteamClient> logger)
{
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };
    private static readonly Regex YearRegex = new(@"\b(19|20)\d{2}\b", RegexOptions.Compiled);

    private readonly string _steamApiKey = steamSettings.Value.ApiKey;

    public sealed record SteamStoreMetadata(
        string? Developer,
        string? Publisher,
        string? CoverImage,
        int? ReleaseYear,
        string[] Genres,
        int? Metacritic);

    public abstract record AchievementFetchResult
    {
        public sealed record Ok(int Unlocked, int Total, DateTime? LastUnlockUtc) : AchievementFetchResult;
        public sealed record NoStats : AchievementFetchResult;
        public sealed record PrivacyForbidden(string? Body) : AchievementFetchResult;
        public sealed record HttpError(HttpStatusCode StatusCode, string? Body) : AchievementFetchResult;
    }

    public Task<List<SteamGame>> GetOwnedGamesAsync(string steamId, CancellationToken cancellationToken = default) =>
        CallSteamApiAsync<SteamGamesResponse, List<SteamGame>>(
            "GetOwnedGames",
            steamId,
            "include_appinfo=1&include_played_free_games=0&include_free_sub=0",
            r => r?.Response.Games ?? [],
            cancellationToken);

    public Task<List<RecentlyPlayedGame>> GetRecentlyPlayedGamesAsync(string steamId, CancellationToken cancellationToken = default) =>
        CallSteamApiAsync<RecentlyPlayedGamesResponse, List<RecentlyPlayedGame>>(
            "GetRecentlyPlayedGames",
            steamId,
            "count=0",
            r => r?.Response.Games ?? [],
            cancellationToken);

    public async Task<AchievementFetchResult> GetPlayerAchievementsAsync(
        string steamId,
        int appId,
        CancellationToken cancellationToken = default)
    {
        var url = $"https://api.steampowered.com/ISteamUserStats/GetPlayerAchievements/v1/?key={_steamApiKey}&steamid={steamId}&appid={appId}";
        using var response = await httpClient.GetAsync(url, cancellationToken);

        if (response.StatusCode == HttpStatusCode.BadRequest)
            return new AchievementFetchResult.NoStats();

        if (response.StatusCode == HttpStatusCode.Forbidden)
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!IsSteamPrivacyError(body))
            {
                logger.LogWarning("Steam achievements 403 non di privacy per AppId {AppId}: {Body}", appId, body);
                return new AchievementFetchResult.HttpError(HttpStatusCode.Forbidden, body);
            }

            return new AchievementFetchResult.PrivacyForbidden(body);
        }

        if (!response.IsSuccessStatusCode)
            return new AchievementFetchResult.HttpError(response.StatusCode, null);

        var stats = await response.Content.ReadFromJsonAsync<PlayerAchievementsResponse>(JsonOptions, cancellationToken);
        var achievements = stats?.Playerstats.Achievements ?? [];
        var total = achievements.Count;
        var unlocked = achievements.Count(a => a.Achieved == 1);
        var lastUnlock = total > 0 && unlocked == total
            ? ToDate(achievements.Max(a => a.Unlocktime))
            : null;

        return new AchievementFetchResult.Ok(unlocked, total, lastUnlock);
    }

    public async Task<(int? AppId, bool Failed)> FindStoreAppIdAsync(
        string title,
        string normalizedTitle,
        CancellationToken cancellationToken = default)
    {
        // shortcut: storesearch è l'endpoint della ricerca dello store, non documentato; se smette di funzionare resta il gioco senza AppID
        var url = $"https://store.steampowered.com/api/storesearch/?term={Uri.EscapeDataString(title)}&l=english&cc=US";
        using var response = await httpClient.GetAsync(url, cancellationToken);
        if (!response.IsSuccessStatusCode) return (null, true);

        var search = await response.Content.ReadFromJsonAsync<StoreSearchResponse>(JsonOptions, cancellationToken);
        var items = search?.Items ?? [];
        var match = GameTitleMatcher.FindBestMatch(items, i => i.Name, title, normalizedTitle);
        return (match?.Id, false);
    }

    public async Task<(SteamStoreMetadata? Metadata, bool RateLimited)> FetchStoreMetadataAsync(
        int appId,
        CancellationToken cancellationToken = default)
    {
        var url = $"https://store.steampowered.com/api/appdetails?appids={appId}&l=english";
        try
        {
            using var response = await httpClient.GetAsync(url, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                var rateLimited = response.StatusCode == HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500;
                return (null, rateLimited);
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);

            if (!doc.RootElement.TryGetProperty(appId.ToString(), out var appNode)
                || !appNode.TryGetProperty("success", out var successProp)
                || successProp.ValueKind != JsonValueKind.True
                || !appNode.TryGetProperty("data", out var dataNode)
                || dataNode.ValueKind != JsonValueKind.Object)
            {
                return (null, false);
            }

            string? developer = dataNode.TryGetProperty("developers", out var devs) && devs.ValueKind == JsonValueKind.Array && devs.GetArrayLength() > 0
                ? devs[0].GetString()
                : null;
            string? publisher = dataNode.TryGetProperty("publishers", out var pubs) && pubs.ValueKind == JsonValueKind.Array && pubs.GetArrayLength() > 0
                ? pubs[0].GetString()
                : null;
            string? coverImage = dataNode.TryGetProperty("header_image", out var header) ? header.GetString() : null;

            int? releaseYear = null;
            if (dataNode.TryGetProperty("release_date", out var relNode)
                && relNode.TryGetProperty("date", out var dateProp)
                && dateProp.GetString() is string dateText
                && YearRegex.Match(dateText) is { Success: true } match
                && int.TryParse(match.Value, out var parsedYear))
            {
                releaseYear = parsedYear;
            }

            var genres = new List<string>();
            if (dataNode.TryGetProperty("genres", out var genresNode) && genresNode.ValueKind == JsonValueKind.Array)
            {
                foreach (var g in genresNode.EnumerateArray())
                {
                    if (g.TryGetProperty("description", out var descProp) && !string.IsNullOrWhiteSpace(descProp.GetString()))
                        genres.Add(descProp.GetString()!.Trim());
                }
            }

            int? metacritic = null;
            if (dataNode.TryGetProperty("metacritic", out var metaNode)
                && metaNode.TryGetProperty("score", out var scoreProp)
                && scoreProp.TryGetInt32(out var score) && score > 0)
            {
                metacritic = score;
            }

            return (new SteamStoreMetadata(
                developer,
                publisher,
                coverImage,
                releaseYear,
                [.. genres.Distinct(StringComparer.OrdinalIgnoreCase)],
                metacritic), false);
        }
        catch (Exception ex) when (ex is JsonException or HttpRequestException)
        {
            return (null, ex is HttpRequestException);
        }
    }

    internal static DateTime? ToDate(long unixSeconds) =>
        unixSeconds > 0 ? DateTimeOffset.FromUnixTimeSeconds(unixSeconds).UtcDateTime : null;

    private static bool IsSteamPrivacyError(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return false;
        try
        {
            var parsed = JsonSerializer.Deserialize<PlayerAchievementsResponse>(body, JsonOptions);
            return !string.IsNullOrEmpty(parsed?.Playerstats?.Error);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private async Task<TResult> CallSteamApiAsync<TResponse, TResult>(
        string method,
        string steamId,
        string extraParams,
        Func<TResponse?, TResult> extractor,
        CancellationToken cancellationToken)
    {
        var url = $"https://api.steampowered.com/IPlayerService/{method}/v1/?key={_steamApiKey}&steamid={steamId}&{extraParams}";
        try
        {
            using var response = await httpClient.GetAsync(url, cancellationToken);
            response.EnsureSuccessStatusCode();
            return extractor(await response.Content.ReadFromJsonAsync<TResponse>(JsonOptions, cancellationToken));
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests)
        {
            throw new InvalidOperationException(
                "Steam API: troppe richieste. Riprova tra 5-10 minuti. Questo limite protegge i server Steam da sovraccarico.", ex);
        }
    }
}
