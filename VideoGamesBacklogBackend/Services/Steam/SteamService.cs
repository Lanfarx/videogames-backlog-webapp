using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using VideoGamesBacklogBackend.Common.Helpers;
using VideoGamesBacklogBackend.DTOs.Games;
using VideoGamesBacklogBackend.DTOs.Steam;
using VideoGamesBacklogBackend.Entities;
using VideoGamesBacklogBackend.Infrastructure.Data;
using VideoGamesBacklogBackend.Interfaces.Activities;
using VideoGamesBacklogBackend.Interfaces.Catalog;
using VideoGamesBacklogBackend.Interfaces.Games;
using VideoGamesBacklogBackend.Interfaces.Steam;
using VideoGamesBacklogBackend.Services.Games;

namespace VideoGamesBacklogBackend.Services.Steam;

public class SteamService(
    SteamClient steamClient,
    SteamSyncCoordinator syncCoordinator,
    AppDbContext context,
    IGameService gameService,
    IActivityService activityService,
    ICatalogService catalogService,
    IMemoryCache cache,
    ILogger<SteamService> logger)
    : ISteamService
{
    // shortcut: massimo giochi arricchiti (Steam Store / RAWG) per sync, alzare se la sync resta veloce
    private const int MaxEnrichPerSync = 25;
    // shortcut: massimo giochi mai controllati per achievement a sync (1 chiamata ciascuno), alzare se la sync resta veloce
    private const int MaxNewAchievementChecksPerSync = 100;
    // shortcut: massimo giochi senza AppID cercati sullo store per sync (1 chiamata ciascuno)
    private const int MaxAppIdLookupsPerSync = 100;
    private const int AbandonAfterDays = 30;
    private const int RecentlyPlayedDays = 14;

    public Task<List<SteamGame>> GetSteamGamesAsync(string steamId, CancellationToken cancellationToken = default) =>
        steamClient.GetOwnedGamesAsync(steamId, cancellationToken);

    public Task<List<RecentlyPlayedGame>> GetRecentlyPlayedGamesAsync(string steamId, CancellationToken cancellationToken = default) =>
        steamClient.GetRecentlyPlayedGamesAsync(steamId, cancellationToken);

    /// <summary>
    /// Aggiorna ore, ultima sessione, stato e achievement dei giochi Steam già in libreria. Non aggiunge giochi:
    /// quelli nuovi passano dalla lista "Da importare".
    /// </summary>
    public Task<SteamSyncResponse> SyncSteamGamesAsync(int userId, CancellationToken cancellationToken = default) =>
        syncCoordinator.RunWithUserLockAsync(userId, ct => SyncSteamGamesCoreAsync(userId, ct), cancellationToken);

    private async Task<SteamSyncResponse> SyncSteamGamesCoreAsync(int userId, CancellationToken cancellationToken)
    {
        var user = await GetUserWithSteamIdAsync(userId, cancellationToken);
        var ownedTask = steamClient.GetOwnedGamesAsync(user.SteamId!, cancellationToken);
        // I posseduti escludono i F2P: i giocati di recente coprono quelli già in libreria
        var recentTask = steamClient.GetRecentlyPlayedGamesAsync(user.SteamId!, cancellationToken);
        await Task.WhenAll(ownedTask, recentTask);

        var owned = ownedTask.Result;
        var recent = recentTask.Result;
        var ownedIds = owned.Select(o => o.Appid).ToHashSet();
        var steamGames = owned.Concat(recent.Where(r => !ownedIds.Contains(r.Appid))).ToList();
        var byAppId = steamGames.ToDictionary(g => g.Appid);
        var byExactTitle = steamGames.GroupBy(g => g.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        // La normalizzazione toglie "Remastered", "HD", ecc.: un titolo normalizzato condiviso da più giochi Steam non identifica nessuno
        var byUniqueTitle = steamGames.GroupBy(g => GameTitleMatcher.GetFullyNormalizedTitle(g.Name))
            .Where(g => g.Count() == 1)
            .ToDictionary(g => g.Key, g => g.First());

        var library = await context.Games
            .Where(g => g.UserId == userId && g.Platform == "Steam")
            .ToListAsync(cancellationToken);

        var now = DateTime.UtcNow;
        // Stato di partenza di ogni gioco: il riepilogo si calcola alla fine confrontandolo con lo stato finale.
        // Matched = trovato tra posseduti o recenti; gli altri (es. Family Sharing non recente) ricevono solo gli achievement
        var tracked = new List<(Game Game, int PreviousHours, GameStatus PreviousStatus, bool Played, bool Matched)>();
        var playtimeUpdates = new List<(Game Game, int NewHours, int PreviousHours, bool WasNotStarted)>();

        foreach (var game in library)
        {
            // Il titolo esatto vince anche sull'AppID salvato: corregge gli AppID associati per errore da un titolo normalizzato ambiguo
            var steamGame = byExactTitle.GetValueOrDefault(game.Title)
                ?? (game.SteamAppId is int appId ? byAppId.GetValueOrDefault(appId) : byUniqueTitle.GetValueOrDefault(game.NormalizedTitle));
            if (steamGame == null)
            {
                tracked.Add((game, game.HoursPlayed, game.Status, false, false));
                continue;
            }
            if (game.SteamAppId is int oldAppId && oldAppId != steamGame.Appid)
            {
                game.AchievementsUnlocked = game.AchievementsTotal = null; // erano quelli dell'altro gioco: si ricontrollano
            }

            var hours = ToHours(steamGame.PlaytimeForever);
            var lastPlayed = SteamClient.ToDate(steamGame.RtimeLastPlayed);
            // Se un gioco prima privo di ore/sessione (es. non ancora acquistato o privato) ora è giocato, si ricontrollano gli achievement
            if (game.AchievementsTotal == 0 && ((game.HoursPlayed == 0 && hours > 0) || (game.LastPlayedAt == null && lastPlayed != null)))
            {
                game.AchievementsUnlocked = game.AchievementsTotal = null;
            }
            // Anche una sessione breve, che non sposta le ore arrotondate, conta come giocato
            var played = hours > game.HoursPlayed || lastPlayed > game.LastPlayedAt;
            tracked.Add((game, game.HoursPlayed, game.Status, played, true));
            game.SteamAppId = steamGame.Appid;
            // I giochi solo nei "giocati di recente" non hanno rtime: se le ore sono salite, la sessione è recente
            game.LastPlayedAt = lastPlayed ?? (played ? now : game.LastPlayedAt);
            if (hours != game.HoursPlayed)
            {
                playtimeUpdates.Add(GameRules.ApplyPlaytimeChange(game, hours));
            }
        }

        await FindMissingAppIdsAsync(library, cancellationToken);
        var warning = await UpdateAchievementsAsync(
            user.SteamId!,
            tracked.Where(t => t.Game.SteamAppId != null).Select(t => (t.Game, t.Played, t.Matched)).ToList(),
            profileHasPublicGames: owned.Count > 0 || recent.Count > 0,
            cancellationToken);

        var today = DateOnly.FromDateTime(now);
        var statusChanges = new List<(Game Game, GameStatus NewStatus, string PreviousStatus)>();
        foreach (var (game, _, _, played, matched) in tracked)
        {
            var next = NextStatus(game, played, now);
            // Dei giochi non trovati Steam non dice né ore né ultima sessione: per loro vale solo il Platino
            if (next is not { } nextStatus || nextStatus == game.Status || (!matched && nextStatus != GameStatus.Platinum))
                continue;

            var (changed, previousStatus) = GameRules.ApplyStatusTransition(game, nextStatus, today);
            if (changed)
                statusChanges.Add((game, nextStatus, previousStatus.ToString()));
        }

        await activityService.CreatePlaytimeBulkActivityAsync(playtimeUpdates, userId, ActivitySource.Steam);
        await activityService.CreateStatusChangeBulkActivityAsync(statusChanges, userId, ActivitySource.Steam);

        var updatedGames = tracked
            .Where(t => t.Game.HoursPlayed != t.PreviousHours || t.Game.Status != t.PreviousStatus)
            .Select(t => new UpdatedGameInfo
            {
                GameTitle = t.Game.Title,
                PreviousHours = t.PreviousHours,
                NewHours = t.Game.HoursPlayed,
                HoursAdded = t.Game.HoursPlayed - t.PreviousHours,
                StatusChanged = t.Game.Status != t.PreviousStatus,
                PreviousStatus = t.PreviousStatus.ToString(),
                NewStatus = t.Game.Status.ToString()
            })
            .ToList();
        var statusChangesCount = updatedGames.Count(u => u.StatusChanged);

        var enrichedCount = await EnrichMissingDataAsync(library, cancellationToken);
        user.LastSteamSyncAt = now;
        await context.SaveChangesAsync(cancellationToken);

        if (updatedGames.Count > 0 || enrichedCount > 0)
        {
            cache.Remove(GameRules.UserStatsCacheKey(userId));
        }

        var pendingCount = (await BuildCandidatesAsync(owned, userId, user.ExcludedSteamAppIds, false, cancellationToken))
            .Count(c => c.LastPlayedAt >= now.AddDays(-RecentlyPlayedDays));

        var message = $"{playtimeUpdates.Count} giochi aggiornati con le ore di Steam";
        if (statusChangesCount > 0) message += $", {statusChangesCount} cambi di stato";
        if (enrichedCount > 0) message += $", dati mancanti completati per {enrichedCount} giochi";

        return new SteamSyncResponse
        {
            Message = message,
            Count = updatedGames.Count + enrichedCount,
            UpdatedGames = updatedGames,
            PendingCount = pendingCount,
            Warning = warning
        };
    }

    public async Task<List<SteamCandidateDto>> GetCandidatesAsync(int userId, bool ignored, CancellationToken cancellationToken = default)
    {
        var user = await GetUserWithSteamIdAsync(userId, cancellationToken);
        var owned = await steamClient.GetOwnedGamesAsync(user.SteamId!, cancellationToken);
        return await BuildCandidatesAsync(owned, userId, user.ExcludedSteamAppIds, ignored, cancellationToken);
    }

    public async Task<int> ImportGamesAsync(int userId, List<SteamImportItem> items, CancellationToken cancellationToken = default)
    {
        if (items.Any(i => i.Price < 0 && i.Price != -1))
            throw new ArgumentException("Il prezzo non può essere negativo.");

        // Nome, ore e ultima sessione vengono da Steam, non dal client: si importano solo candidati veri
        var candidates = (await GetCandidatesAsync(userId, false, cancellationToken)).ToDictionary(c => c.AppId);
        var games = items
            .Where(i => candidates.ContainsKey(i.AppId))
            .Select(i =>
            {
                var c = candidates[i.AppId];
                return new CreateGameDto
                {
                    Title = c.Name,
                    Platform = "Steam",
                    SteamAppId = c.AppId,
                    CoverImage = c.CoverImage,
                    HoursPlayed = c.HoursPlayed,
                    LastPlayedAt = c.LastPlayedAt,
                    Status = GameRules.TryParseStatus(i.Status, out var status) ? status.ToString() : c.SuggestedStatus,
                    Price = i.Price,
                    PurchaseDate = i.PurchaseDate
                };
            })
            .ToList();

        return games.Count > 0 ? (await gameService.AddGamesBulkAsync(userId, games, ActivitySource.Steam)).Count : 0;
    }

    public async Task SetIgnoredAsync(int userId, List<int> appIds, bool ignored, CancellationToken cancellationToken = default)
    {
        var user = await context.Users.FirstAsync(u => u.Id == userId, cancellationToken);
        user.ExcludedSteamAppIds = ignored
            ? [.. user.ExcludedSteamAppIds.Union(appIds)]
            : [.. user.ExcludedSteamAppIds.Except(appIds)];
        await context.SaveChangesAsync(cancellationToken);
    }

    private async Task<List<SteamCandidateDto>> BuildCandidatesAsync(
        List<SteamGame> owned,
        int userId,
        IReadOnlyCollection<int> excludedAppIds,
        bool ignored,
        CancellationToken cancellationToken)
    {
        var library = await context.Games
            .AsNoTracking()
            .Where(g => g.UserId == userId)
            .Select(g => new { g.SteamAppId, g.NormalizedTitle })
            .ToListAsync(cancellationToken);

        var appIds = library.Where(g => g.SteamAppId != null).Select(g => g.SteamAppId!.Value).ToHashSet();
        // Per titolo solo i giochi senza AppID: altrimenti Oblivion Remastered in libreria nasconderebbe Oblivion
        var titles = library.Where(g => g.SteamAppId == null).Select(g => g.NormalizedTitle).ToHashSet();

        return BuildCandidates(owned, appIds, titles, excludedAppIds.ToHashSet(), ignored, DateTime.UtcNow);
    }

    internal static List<SteamCandidateDto> BuildCandidates(
        List<SteamGame> owned,
        IReadOnlySet<int> existingAppIds,
        IReadOnlySet<string> existingManualTitles,
        IReadOnlySet<int> excludedAppIds,
        bool ignored,
        DateTime now) =>
        owned
            .Where(s => excludedAppIds.Contains(s.Appid) == ignored
                        && !existingAppIds.Contains(s.Appid)
                        && !existingManualTitles.Contains(GameTitleMatcher.GetFullyNormalizedTitle(s.Name)))
            .Select(s =>
            {
                var hours = ToHours(s.PlaytimeForever);
                var lastPlayed = SteamClient.ToDate(s.RtimeLastPlayed);
                return new SteamCandidateDto
                {
                    AppId = s.Appid,
                    Name = s.Name,
                    CoverImage = $"https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/{s.Appid}/header.jpg",
                    HoursPlayed = hours,
                    LastPlayedAt = lastPlayed,
                    SuggestedStatus = (hours == 0 ? GameStatus.NotStarted
                        : lastPlayed >= now.AddDays(-AbandonAfterDays) ? GameStatus.InProgress
                        : GameStatus.Abandoned).ToString()
                };
            })
            .OrderByDescending(c => c.LastPlayedAt)
            .ThenBy(c => c.Name)
            .ToList();

    /// <summary>
    /// Regole di stato automatiche dei giochi Steam: Platino al 100% degli achievement ha la precedenza,
    /// poi abbandono dopo 30 giorni senza sessioni e ripresa alla sessione successiva. Completato non si tocca.
    /// </summary>
    internal static GameStatus? NextStatus(Game game, bool playedSinceLastSync, DateTime now)
    {
        if (game.AchievementsTotal > 0 && game.AchievementsUnlocked == game.AchievementsTotal)
            return GameStatus.Platinum;
        return game.Status switch
        {
            GameStatus.Abandoned when playedSinceLastSync => GameStatus.InProgress,
            GameStatus.InProgress when game.LastPlayedAt < now.AddDays(-AbandonAfterDays) => GameStatus.Abandoned,
            _ => null
        };
    }

    /// <summary>
    /// Achievement dei giochi appena giocati, più qualche gioco mai controllato. Restituisce un avviso se Steam rifiuta
    /// (dettagli di gioco del profilo privati o limite di richieste): si riprova alla prossima sync.
    /// </summary>
    // Sequenziale di proposito: poche chiamate a sync, e in parallelo si rischia il limite di richieste Steam
    private async Task<string?> UpdateAchievementsAsync(
        string steamId,
        List<(Game Game, bool Played, bool Matched)> games,
        bool profileHasPublicGames,
        CancellationToken cancellationToken)
    {
        var playedGames = games.Where(g => g.Played && g.Game.AchievementsTotal != 0);
        var newGames = games
            .Where(g => g.Game.AchievementsTotal == null && !g.Played)
            .OrderByDescending(g => g.Matched)
            .Take(MaxNewAchievementChecksPerSync);
        var toCheck = playedGames.Concat(newGames);

        var succeededCount = 0;
        var anyGameHasAchievements = games.Any(g => g.Game.AchievementsTotal > 0);
        var forbiddenMatchedGames = new List<Game>();

        foreach (var (game, _, matched) in toCheck)
        {
            var result = await steamClient.GetPlayerAchievementsAsync(steamId, game.SteamAppId!.Value, cancellationToken);
            switch (result)
            {
                case SteamClient.AchievementFetchResult.NoStats:
                    // "Requested app has no stats": il gioco non ha achievement, non si richiede più
                    game.AchievementsUnlocked = game.AchievementsTotal = 0;
                    succeededCount++;
                    break;

                case SteamClient.AchievementFetchResult.PrivacyForbidden:
                    // Se GetOwnedGames e GetRecentlyPlayedGames sono entrambi vuoti e nessun altro gioco è leggibile, è davvero il profilo privato
                    if (!profileHasPublicGames && succeededCount == 0)
                        return "Achievement non letti: rendi pubblici i dettagli di gioco del profilo Steam";

                    // Profilo pubblico: 403 su singolo gioco (non posseduto, marcato privato su Steam, Family Sharing o app ristretta)
                    logger.LogDebug("Steam achievements 403 per gioco singolo: {Title} (AppId {AppId}, Matched={Matched})", game.Title, game.SteamAppId, matched);
                    if (!matched)
                        game.AchievementsUnlocked = game.AchievementsTotal = 0;
                    else
                        forbiddenMatchedGames.Add(game);
                    break;

                case SteamClient.AchievementFetchResult.HttpError err:
                    return err.StatusCode == HttpStatusCode.Forbidden
                        ? "Achievement non letti (Steam ha risposto 403), si riprova alla prossima sincronizzazione"
                        : $"Achievement non letti (Steam ha risposto {(int)err.StatusCode}), si riprova alla prossima sincronizzazione";

                case SteamClient.AchievementFetchResult.Ok ok:
                    game.AchievementsTotal = ok.Total;
                    game.AchievementsUnlocked = ok.Unlocked;
                    succeededCount++;
                    // Platino: la data è quella dell'ultimo sblocco, non quella della sync (il cambio di stato la conserva)
                    if (ok.Total > 0 && ok.Unlocked == ok.Total && ok.LastUnlockUtc is DateTime lastUnlock)
                        game.PlatinumDate ??= DateOnly.FromDateTime(lastUnlock);
                    break;
            }
        }

        if (forbiddenMatchedGames.Count > 0)
        {
            if (succeededCount > 0 || anyGameHasAchievements)
            {
                // Il profilo è pubblico (altri giochi hanno risposto): questi singoli titoli sono ristretti o privati su Steam
                foreach (var game in forbiddenMatchedGames)
                    game.AchievementsUnlocked = game.AchievementsTotal = 0;
                return null;
            }

            return "Achievement non letti: rendi pubblici i dettagli di gioco del profilo Steam";
        }

        return null;
    }

    /// <summary>
    /// AppID dei giochi Steam in libreria che la sync non trova (es. Family Sharing non giocati di recente), cercati per
    /// titolo esatto sullo store, così se ne leggono gli achievement.
    /// </summary>
    private async Task FindMissingAppIdsAsync(List<Game> games, CancellationToken cancellationToken)
    {
        foreach (var game in games.Where(g => g.SteamAppId == null && g.AchievementsTotal == null).Take(MaxAppIdLookupsPerSync))
        {
            var (appId, failed) = await steamClient.FindStoreAppIdAsync(game.Title, game.NormalizedTitle, cancellationToken);
            if (failed) return; // si riprova alla prossima sync

            if (appId is int matchedId) game.SteamAppId = matchedId;
            // Nessuna corrispondenza sicura: come un gioco senza achievement, non si ritenta a ogni sync
            else game.AchievementsUnlocked = game.AchievementsTotal = 0;
        }
    }

    private async Task<User> GetUserWithSteamIdAsync(int userId, CancellationToken cancellationToken)
    {
        var user = await context.Users.FirstAsync(u => u.Id == userId, cancellationToken);
        return string.IsNullOrEmpty(user.SteamId)
            ? throw new ArgumentException("Collega il tuo account Steam nelle impostazioni.")
            : user;
    }

    private static int ToHours(int minutes) => (int)Math.Round(minutes / 60.0);

    private static bool IsMissingText(string? value) =>
        string.IsNullOrWhiteSpace(value) || value == GameRules.UnknownMetadata;

    private static bool IsMissingCover(string? value) =>
        string.IsNullOrWhiteSpace(value) || value.StartsWith(GameRules.PlaceholderCover, StringComparison.OrdinalIgnoreCase);

    private static bool ApplyMetadata(
        Game game,
        string? developer,
        string? publisher,
        string? coverImage,
        int? releaseYear,
        IReadOnlyCollection<string> genres,
        int? metacritic)
    {
        var changed = false;

        if (IsMissingText(game.Developer) && !IsMissingText(developer))
        {
            game.Developer = developer;
            changed = true;
        }
        if (IsMissingText(game.Publisher) && !IsMissingText(publisher))
        {
            game.Publisher = publisher;
            changed = true;
        }
        if (IsMissingCover(game.CoverImage) && !IsMissingCover(coverImage))
        {
            game.CoverImage = coverImage;
            changed = true;
        }
        if (game.ReleaseYear == 0 && releaseYear is > 0)
        {
            game.ReleaseYear = releaseYear.Value;
            changed = true;
        }
        if (game.Genres.Length == 0 && genres.Count > 0)
        {
            game.Genres = [.. genres];
            changed = true;
        }
        if ((game.Metacritic is null or 0) && metacritic is > 0)
        {
            game.Metacritic = metacritic.Value;
            changed = true;
        }

        return changed;
    }

    /// <summary>
    /// Completa i metadati mancanti dei giochi Steam: usa prima lo Store Steam (appdetails tramite AppID esatto)
    /// e ripiega su RAWG solo con corrispondenza sicura per titolo.
    /// </summary>
    private async Task<int> EnrichMissingDataAsync(List<Game> library, CancellationToken cancellationToken)
    {
        var games = library
            .Where(g => string.IsNullOrEmpty(g.Developer) || (g.SteamAppId != null && (g.Genres.Length == 0 || g.ReleaseYear == 0)))
            .OrderBy(g => g.Developer == GameRules.UnknownMetadata ? 1 : 0)
            .ThenBy(g => g.Id)
            .Take(MaxEnrichPerSync)
            .ToList();

        var enriched = 0;
        var steamStoreRateLimited = false;

        foreach (var game in games)
        {
            var changed = false;

            if (game.SteamAppId is int appId && !steamStoreRateLimited)
            {
                var (meta, rateLimited) = await steamClient.FetchStoreMetadataAsync(appId, cancellationToken);
                if (rateLimited)
                {
                    steamStoreRateLimited = true;
                    logger.LogWarning("Steam Store appdetails limitato o non disponibile durante la sync; fallback su RAWG");
                }
                else if (meta != null)
                {
                    changed |= ApplyMetadata(game, meta.Developer, meta.Publisher, meta.CoverImage, meta.ReleaseYear, meta.Genres, meta.Metacritic);
                }
            }

            var stillNeedsData = string.IsNullOrEmpty(game.Developer)
                || game.Genres.Length == 0
                || game.ReleaseYear == 0
                || game.Metacritic is null or 0;

            if (stillNeedsData && game.Developer != GameRules.UnknownMetadata)
            {
                var search = await catalogService.SearchGamesAsync(game.Title, cancellationToken);
                var match = GameTitleMatcher.FindBestMatch(search.Results, r => r.Title, game.Title, game.NormalizedTitle);

                if (match == null)
                {
                    // Non riprovare la ricerca RAWG a ogni sync: resta il pulsante manuale nella pagina del gioco
                    if (string.IsNullOrEmpty(game.Developer)) game.Developer = GameRules.UnknownMetadata;
                }
                else
                {
                    var details = await catalogService.GetGameDetailsAsync(match.Id.ToString(), cancellationToken);
                    if (details != null)
                    {
                        changed |= ApplyMetadata(game, details.Developer, details.Publisher, details.CoverImage, details.ReleaseYear, details.Genres, details.Metacritic);
                    }
                }
            }

            if (changed) enriched++;
        }

        return enriched;
    }
}
