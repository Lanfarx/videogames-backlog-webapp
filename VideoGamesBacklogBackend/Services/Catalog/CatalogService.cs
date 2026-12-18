using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using VideoGamesBacklogBackend.Common.Configuration;
using VideoGamesBacklogBackend.DTOs.Catalog;
using VideoGamesBacklogBackend.Interfaces.Catalog;
using VideoGamesBacklogBackend.Services.Games;

namespace VideoGamesBacklogBackend.Services.Catalog;

public class CatalogService(
    HttpClient httpClient,
    IMemoryCache cache,
    IOptions<RawgSettings> rawgSettings,
    ILogger<CatalogService> logger)
    : ICatalogService
{
    private static readonly TimeSpan SearchCacheTtl = TimeSpan.FromHours(1);
    private static readonly TimeSpan CatalogCacheTtl = TimeSpan.FromHours(1);
    private static readonly TimeSpan DetailsCacheTtl = TimeSpan.FromHours(24);
    private static readonly TimeSpan SimilarCacheTtl = TimeSpan.FromHours(24);

    private readonly string _apiKey = rawgSettings.Value.ApiKey;
    private readonly string _baseUrl = string.IsNullOrWhiteSpace(rawgSettings.Value.BaseUrl)
        ? "https://api.rawg.io/api"
        : rawgSettings.Value.BaseUrl.TrimEnd('/');

    public Task<CatalogSearchResultDto> SearchGamesAsync(string query, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query))
            return Task.FromResult(new CatalogSearchResultDto());

        var cacheKey = $"catalog_search_{query.Trim().ToLowerInvariant()}";
        var url = $"{_baseUrl}/games?key={Uri.EscapeDataString(_apiKey)}&search={Uri.EscapeDataString(query)}";
        return FetchCachedRawgAsync(
            cacheKey,
            SearchCacheTtl,
            url,
            ParseSearchResult,
            new CatalogSearchResultDto(),
            $"searching games for '{query}'",
            cancellationToken);
    }

    public Task<CatalogGameDto?> GetGameDetailsAsync(string gameId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(gameId))
            return Task.FromResult<CatalogGameDto?>(null);

        var cacheKey = $"catalog_details_{gameId.Trim().ToLowerInvariant()}";
        var url = $"{_baseUrl}/games/{Uri.EscapeDataString(gameId)}?key={Uri.EscapeDataString(_apiKey)}";
        return FetchCachedRawgAsync<CatalogGameDto?>(
            cacheKey,
            DetailsCacheTtl,
            url,
            root => MapJsonElementToGameDto(root),
            null,
            $"fetching game details for '{gameId}'",
            cancellationToken);
    }

    public Task<CatalogSearchResultDto> GetPaginatedGamesAsync(
        int page,
        int pageSize,
        string? search,
        string? ordering,
        string? platforms,
        CancellationToken cancellationToken = default)
    {
        var safePage = Math.Max(1, page);
        var safePageSize = Math.Clamp(pageSize, 1, 80);
        var cacheKey = $"catalog_page_{safePage}_{safePageSize}_{search ?? ""}_{ordering ?? ""}_{platforms ?? ""}";

        var queryParams = new List<string>
        {
            $"key={Uri.EscapeDataString(_apiKey)}",
            $"page={safePage}",
            $"page_size={safePageSize}"
        };

        if (!string.IsNullOrWhiteSpace(search))
            queryParams.Add($"search={Uri.EscapeDataString(search)}");

        if (!string.IsNullOrWhiteSpace(ordering))
            queryParams.Add($"ordering={Uri.EscapeDataString(ordering)}");

        if (!string.IsNullOrWhiteSpace(platforms))
            queryParams.Add($"platforms={Uri.EscapeDataString(platforms)}");

        var url = $"{_baseUrl}/games?{string.Join("&", queryParams)}";
        return FetchCachedRawgAsync(
            cacheKey,
            CatalogCacheTtl,
            url,
            ParseSearchResult,
            new CatalogSearchResultDto(),
            "fetching paginated games",
            cancellationToken);
    }

    public Task<List<CatalogGameDto>> GetSimilarGamesAsync(
        List<int> genreIds,
        int excludeId,
        int count,
        int? metacritic,
        CancellationToken cancellationToken = default)
    {
        var targetCount = Math.Clamp(count, 1, 20);
        var genresParam = string.Join(",", genreIds ?? []);
        var cacheKey = $"catalog_similar_{genresParam}_{excludeId}_{targetCount}_{metacritic ?? 0}";

        var queryParams = new List<string>
        {
            $"key={Uri.EscapeDataString(_apiKey)}",
            "exclude_additions=true",
            "ordering=-rating,-metacritic,-released",
            $"page_size={Math.Min(40, targetCount * 3)}",
            "platforms=1,4,7,18,22,186,187",
            $"dates=2000-01-01,{DateTime.UtcNow:yyyy-MM-dd}"
        };

        if (!string.IsNullOrWhiteSpace(genresParam))
            queryParams.Add($"genres={Uri.EscapeDataString(genresParam)}");

        if (metacritic.HasValue && metacritic.Value > 0)
        {
            var range = metacritic.Value > 80 ? 15 : metacritic.Value > 60 ? 20 : 25;
            var minMeta = Math.Max(0, metacritic.Value - range);
            var maxMeta = Math.Min(100, metacritic.Value + range);
            queryParams.Add($"metacritic={minMeta},{maxMeta}");
        }
        else
        {
            queryParams.Add("metacritic=60,100");
        }

        var url = $"{_baseUrl}/games?{string.Join("&", queryParams)}";
        return FetchCachedRawgAsync(
            cacheKey,
            SimilarCacheTtl,
            url,
            root => ParseGameResults(root)
                .Where(mapped =>
                {
                    var titleLower = mapped.Title.ToLowerInvariant();
                    return mapped.Id != excludeId
                        && !string.IsNullOrWhiteSpace(mapped.CoverImage)
                        && mapped.CoverImage != GameRules.PlaceholderCover
                        && mapped.ReleaseYear.HasValue
                        && mapped.Rating >= 3.0
                        && mapped.RatingsCount >= 5
                        && !titleLower.Contains("dlc")
                        && !titleLower.Contains("expansion")
                        && !titleLower.Contains("season pass");
                })
                .OrderByDescending(g => CalculateSimilarityScore(g, metacritic))
                .Take(targetCount)
                .ToList(),
            [],
            "fetching similar games",
            cancellationToken);
    }

    private async Task<T> FetchCachedRawgAsync<T>(
        string cacheKey,
        TimeSpan ttl,
        string url,
        Func<JsonElement, T> parser,
        T fallback,
        string operationName,
        CancellationToken cancellationToken)
    {
        if (cache.TryGetValue(cacheKey, out T? cached) && cached != null)
            return cached;

        if (string.IsNullOrWhiteSpace(_apiKey))
        {
            logger.LogWarning("RAWG API key is not configured in RawgSettings. Please configure RAWG_API_KEY.");
            return fallback;
        }

        try
        {
            using var response = await httpClient.GetAsync(url, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("RAWG failed ({StatusCode}) while {Operation}", response.StatusCode, operationName);
                return fallback;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);

            var result = parser(doc.RootElement);
            if (result != null)
                cache.Set(cacheKey, result, ttl);

            return result;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Error occurred on RAWG while {Operation}", operationName);
            return fallback;
        }
    }

    private static CatalogSearchResultDto ParseSearchResult(JsonElement root)
    {
        var count = root.TryGetProperty("count", out var countProp) ? countProp.GetInt32() : 0;
        return new CatalogSearchResultDto
        {
            Count = count,
            Results = ParseGameResults(root)
        };
    }

    private static List<CatalogGameDto> ParseGameResults(JsonElement root)
    {
        var games = new List<CatalogGameDto>();
        if (!root.TryGetProperty("results", out var resultsProp) || resultsProp.ValueKind != JsonValueKind.Array)
            return games;

        foreach (var item in resultsProp.EnumerateArray())
        {
            var mapped = MapJsonElementToGameDto(item);
            if (!string.IsNullOrWhiteSpace(mapped.Title))
                games.Add(mapped);
        }

        return games;
    }

    private static double CalculateSimilarityScore(CatalogGameDto game, int? originalMetacritic)
    {
        double score = game.Rating * 10.0;
        score += Math.Log10(game.RatingsCount + 1) * 5.0;

        if (originalMetacritic.HasValue && originalMetacritic.Value > 0 && game.Metacritic > 0)
        {
            var metacriticDiff = Math.Abs(game.Metacritic - originalMetacritic.Value);
            score += Math.Max(0, 20 - metacriticDiff);
        }
        else if (game.Metacritic > 0)
        {
            score += game.Metacritic * 0.2;
        }

        if (game.ReleaseYear.HasValue)
        {
            var currentYear = DateTime.UtcNow.Year;
            var yearDiff = Math.Abs(currentYear - game.ReleaseYear.Value);
            if (yearDiff <= 3) score += 10.0;
            else if (yearDiff > 10) score -= 5.0;
        }

        return score;
    }

    private static CatalogGameDto MapJsonElementToGameDto(JsonElement element)
    {
        var dto = new CatalogGameDto();

        if (element.TryGetProperty("id", out var idProp) && idProp.TryGetInt32(out var id))
            dto.Id = id;

        if (element.TryGetProperty("name", out var nameProp))
            dto.Title = nameProp.GetString() ?? string.Empty;

        // Recupero descrizione: preferisci description_raw se presente (prive di tag HTML)
        if (element.TryGetProperty("description_raw", out var descRawProp) && !string.IsNullOrWhiteSpace(descRawProp.GetString()))
            dto.Description = descRawProp.GetString()!;
        else if (element.TryGetProperty("description", out var descProp) && !string.IsNullOrWhiteSpace(descProp.GetString()))
            dto.Description = descProp.GetString()!;
        else
            dto.Description = "Nessuna descrizione disponibile.";

        if (element.TryGetProperty("background_image", out var bgProp) && !string.IsNullOrWhiteSpace(bgProp.GetString()))
            dto.CoverImage = bgProp.GetString()!;
        else
            dto.CoverImage = GameRules.PlaceholderCover;

        if (element.TryGetProperty("developers", out var devsProp) && devsProp.ValueKind == JsonValueKind.Array && devsProp.GetArrayLength() > 0)
        {
            var firstDev = devsProp[0];
            if (firstDev.TryGetProperty("name", out var devName))
                dto.Developer = devName.GetString() ?? GameRules.UnknownMetadata;
        }

        if (element.TryGetProperty("publishers", out var pubsProp) && pubsProp.ValueKind == JsonValueKind.Array && pubsProp.GetArrayLength() > 0)
        {
            var firstPub = pubsProp[0];
            if (firstPub.TryGetProperty("name", out var pubName))
                dto.Publisher = pubName.GetString() ?? GameRules.UnknownMetadata;
        }

        if (element.TryGetProperty("released", out var relProp) && !string.IsNullOrWhiteSpace(relProp.GetString()))
        {
            if (DateTime.TryParse(relProp.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var relDate))
                dto.ReleaseYear = relDate.Year;
        }

        if (element.TryGetProperty("genres", out var genresProp) && genresProp.ValueKind == JsonValueKind.Array)
        {
            foreach (var g in genresProp.EnumerateArray())
            {
                if (g.TryGetProperty("name", out var gName) && !string.IsNullOrWhiteSpace(gName.GetString()))
                    dto.Genres.Add(gName.GetString()!);
            }
        }

        if (element.TryGetProperty("metacritic", out var metaProp) && metaProp.ValueKind == JsonValueKind.Number && metaProp.TryGetInt32(out var meta))
            dto.Metacritic = meta > 0 ? meta : 0;

        if (element.TryGetProperty("rating", out var ratingProp) && ratingProp.ValueKind == JsonValueKind.Number && ratingProp.TryGetDouble(out var rating))
            dto.Rating = rating;

        if (element.TryGetProperty("platforms", out var platformsProp) && platformsProp.ValueKind == JsonValueKind.Array)
        {
            foreach (var p in platformsProp.EnumerateArray())
            {
                if (p.TryGetProperty("platform", out var innerPlatform) && innerPlatform.TryGetProperty("name", out var pName) && !string.IsNullOrWhiteSpace(pName.GetString()))
                    dto.Platforms.Add(pName.GetString()!);
            }
        }

        if (element.TryGetProperty("ratings_count", out var ratingsCountProp) && ratingsCountProp.ValueKind == JsonValueKind.Number && ratingsCountProp.TryGetInt32(out var ratingsCount))
            dto.RatingsCount = ratingsCount;

        return dto;
    }
}
