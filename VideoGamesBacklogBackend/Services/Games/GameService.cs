using AutoMapper;
using JetBrains.Annotations;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using VideoGamesBacklogBackend.Common.DTOs.Pagination;
using VideoGamesBacklogBackend.Common.Extensions;
using VideoGamesBacklogBackend.DTOs.Games;
using VideoGamesBacklogBackend.DTOs.Games.Update;
using VideoGamesBacklogBackend.Entities;
using VideoGamesBacklogBackend.Infrastructure.Data;
using VideoGamesBacklogBackend.Interfaces.Activities;
using VideoGamesBacklogBackend.Interfaces.Games;
using VideoGamesBacklogBackend.Interfaces.Social;
using VideoGamesBacklogBackend.Common.Helpers;

namespace VideoGamesBacklogBackend.Services.Games;

[UsedImplicitly]
public class GameService(
    AppDbContext dbContext,
    IActivityService activityService,
    IFriendshipService friendshipService,
    IMapper mapper,
    IMemoryCache cache,
    ILogger<GameService> logger)
    : IGameService
{
    public async Task<List<GameDto>> GetAllGamesAsync(int userId)
    {
        var games = await dbContext.Games.AsNoTracking().AsSplitQuery().Where(g => g.UserId == userId).ToListAsync();
        return mapper.Map<List<GameDto>>(games);
    }

    public async Task<GameDto?> GetGameByIdAsync(int userId, int gameId)
    {
        var game = await dbContext.Games.GetByIdAndUserOrThrowAsync(gameId, userId, q => q.AsSplitQuery().Include(g => g.Comments));
        return mapper.Map<GameDto>(game);
    }

    public async Task<GameDto?> GetGameByTitleAsync(int userId, string title)
    {
        var normalizedTitle = GameTitleMatcher.GetFullyNormalizedTitle(title);
        var game = await dbContext.Games.AsNoTracking().AsSplitQuery().Include(g => g.Comments)
            .FirstOrDefaultAsync(g => g.NormalizedTitle == normalizedTitle && g.UserId == userId);
            
        return game == null ? throw new KeyNotFoundException("Gioco non trovato.") : mapper.Map<GameDto>(game);
    }

    public async Task<GamePublicInfoDto?> GetGamePublicInfoByIdAsync(int gameId, int? currentUserId = null)
    {
        var game = await dbContext.Games
            .AsNoTracking()
            .Include(g => g.User)
            .FirstOrDefaultAsync(g => g.Id == gameId);

        if (game == null) throw new KeyNotFoundException("Gioco non trovato.");

        var canShowReview = false;

        if (game.User == null || !currentUserId.HasValue)
            return CreateGame(game, canShowReview);
        var isOwner = game.User.Id == currentUserId.Value;

        if (game.Review == null) return CreateGame(game, canShowReview);
        if (isOwner)
        {
            canShowReview = true;
        }
        else
        {
            canShowReview = await CanViewReview(game.Review, game.User, currentUserId.Value);
        }

        return CreateGame(game, canShowReview);
    }

    private static GamePublicInfoDto CreateGame(Game game, bool canShowReview)
    {
        return new GamePublicInfoDto
        {
            Id = game.Id,
            Title = game.Title,
            Platform = game.Platform,
            ReleaseYear = game.ReleaseYear,
            CoverImage = game.CoverImage,
            Developer = game.Developer,
            Publisher = game.Publisher,
            UserId = game.UserId,
            Review = canShowReview && game.Review != null
                ? new GamePublicReviewDto
                {
                    Text = game.Review.Text,
                    Gameplay = game.Review.Gameplay,
                    Graphics = game.Review.Graphics,
                    Story = game.Review.Story,
                    Sound = game.Review.Sound,
                    Date = game.Review.Date,
                    IsPublic = game.Review.IsPublic
                }
                : null
        };
    }

    public async Task<GameDto> AddGameAsync(int userId, CreateGameDto gameDto)
    {
        var game = mapper.Map<Game>(gameDto);
        game.UserId = userId;
        game.NormalizedTitle = GameTitleMatcher.GetFullyNormalizedTitle(game.Title);

        // Stessa deduplica di AddGamesBulkAsync: per titolo solo contro i giochi senza AppID (Oblivion vs Oblivion Remastered)
        var userGames = dbContext.Games.Where(g => g.UserId == userId);
        var exists = game.SteamAppId is int appId
            ? await userGames.AnyAsync(g => g.SteamAppId == appId)
            : await userGames.AnyAsync(g => g.SteamAppId == null && g.NormalizedTitle == game.NormalizedTitle);
        if (exists) throw new InvalidOperationException("Hai già questo gioco nel tuo backlog.");

        if (gameDto.Review != null)
        {
            game.Review = new GameReview
            {
                Text = gameDto.Review.Text,
                Gameplay = gameDto.Review.Gameplay,
                Graphics = gameDto.Review.Graphics,
                Story = gameDto.Review.Story,
                Sound = gameDto.Review.Sound,
                Date = gameDto.Review.Date,
                IsPublic = gameDto.Review.IsPublic
            };
        }

        SetInitialGameStatusAndDates(game);

        dbContext.Games.Add(game);
        activityService.CreateAddGameActivity(game, userId);

        var wishlistItem = await dbContext.Wishlists
            .FirstOrDefaultAsync(w => w.UserId == userId && w.NormalizedTitle == game.NormalizedTitle);
        if (wishlistItem != null)
        {
            dbContext.Wishlists.Remove(wishlistItem);
        }

        await dbContext.SaveChangesAsync();

        InvalidateUserStatsCache(userId);
        return mapper.Map<GameDto>(game);
    }

    private static DateOnly? ClearIfMin(DateOnly date) => date == DateOnly.MinValue ? null : date;

    public async Task<GameDto?> UpdateGameAsync(int userId, int gameId, UpdateGameDto updateDto)
    {
        var game = await dbContext.Games.GetByIdAndUserOrThrowAsync(gameId, userId);

        if (!string.IsNullOrWhiteSpace(updateDto.Title))
        {
            game.Title = updateDto.Title;
            game.NormalizedTitle = GameTitleMatcher.GetFullyNormalizedTitle(game.Title);
        }
        if (updateDto.Platform != null) game.Platform = updateDto.Platform;
        if (updateDto.Genres != null) game.Genres = updateDto.Genres;
        if (updateDto.CoverImage != null) game.CoverImage = updateDto.CoverImage;
        if (updateDto.Developer != null) game.Developer = updateDto.Developer;
        if (updateDto.Publisher != null) game.Publisher = updateDto.Publisher;
        if (updateDto.Notes != null) game.Notes = updateDto.Notes;

        if (updateDto.CompletionDate.HasValue) game.CompletionDate = ClearIfMin(updateDto.CompletionDate.Value);
        if (updateDto.PlatinumDate.HasValue) game.PlatinumDate = ClearIfMin(updateDto.PlatinumDate.Value);
        if (updateDto.PurchaseDate.HasValue) game.PurchaseDate = ClearIfMin(updateDto.PurchaseDate.Value);

        if (updateDto.Price.HasValue) game.Price = updateDto.Price.Value == -2 ? null : updateDto.Price.Value;
        if (updateDto.Metacritic.HasValue) game.Metacritic = updateDto.Metacritic.Value <= 0 ? null : updateDto.Metacritic.Value;
        if (updateDto.ReleaseYear.HasValue) game.ReleaseYear = updateDto.ReleaseYear.Value;

        if (updateDto.Rating is { } rating && rating != game.Rating)
        {
            var previousRating = game.Rating;
            game.Rating = rating;
            await activityService.CreateRatingActivityAsync(game, rating, previousRating, userId);
        }

        if (updateDto.Review != null)
        {
            game.Review ??= new GameReview();

            if (updateDto.Review.Text != null) game.Review.Text = updateDto.Review.Text;
            if (updateDto.Review.Gameplay.HasValue) game.Review.Gameplay = updateDto.Review.Gameplay.Value;
            if (updateDto.Review.Graphics.HasValue) game.Review.Graphics = updateDto.Review.Graphics.Value;
            if (updateDto.Review.Story.HasValue) game.Review.Story = updateDto.Review.Story.Value;
            if (updateDto.Review.Sound.HasValue) game.Review.Sound = updateDto.Review.Sound.Value;
            if (updateDto.Review.Date != null) game.Review.Date = updateDto.Review.Date;
            if (updateDto.Review.IsPublic.HasValue) game.Review.IsPublic = updateDto.Review.IsPublic.Value;
        }

        if (!string.IsNullOrEmpty(updateDto.Status))
            await StatusChangeFunctionAsync(updateDto.Status, game, userId);

        if (updateDto.HoursPlayed.HasValue)
            await PlaytimeChangeFunctionAsync(updateDto.HoursPlayed.Value, game, userId);

        await dbContext.SaveChangesAsync();
        InvalidateUserStatsCache(userId);
        return mapper.Map<GameDto>(game);
    }

    public async Task<GameDto?> UpdateGameStatusAsync(int userId, int gameId, string status)
    {
        var game = await dbContext.Games.GetByIdAndUserOrThrowAsync(gameId, userId);

        await StatusChangeFunctionAsync(status, game, userId);
        await dbContext.SaveChangesAsync();
        InvalidateUserStatsCache(userId);
        return mapper.Map<GameDto>(game);
    }

    private async Task StatusChangeFunctionAsync(string status, Game game, int userId, ActivitySource source = ActivitySource.Manual)
    {
        var previousStatus = game.Status.ToString();
        var today = DateOnly.FromDateTime(DateTime.UtcNow);

        // Lo stesso stato non è un cambio: riscriverebbe le date di completamento e duplicherebbe l'attività
        if (Enum.TryParse<GameStatus>(status, out var newStatus) && newStatus != game.Status)
        {
            game.Status = newStatus;

            switch (newStatus)
            {
                case GameStatus.Completed:
                    game.CompletionDate = today;
                    game.PlatinumDate = null;
                    break;
                case GameStatus.Platinum:
                    game.PlatinumDate ??= today; // già impostata solo dalla sync Steam (ultimo achievement) o dall'utente nella stessa modifica
                    game.CompletionDate ??= game.PlatinumDate;
                    break;
                case GameStatus.NotStarted:
                case GameStatus.InProgress:
                case GameStatus.Abandoned:
                default:
                    if (previousStatus is "Completed" or "Platinum")
                    {
                        game.CompletionDate = null;
                        game.PlatinumDate = null;
                    }
                    break;
            }

            await activityService.CreateStatusChangeActivityAsync(game, newStatus, previousStatus, userId, source);
        }
    }

    public async Task<GameDto?> UpdateGamePlaytimeAsync(int userId, int gameId, int hoursPlayed)
    {
        var game = await dbContext.Games.GetByIdAndUserOrThrowAsync(gameId, userId);

        await PlaytimeChangeFunctionAsync(hoursPlayed, game, userId);
        await dbContext.SaveChangesAsync();
        InvalidateUserStatsCache(userId);
        return mapper.Map<GameDto>(game);
    }

    private async Task PlaytimeChangeFunctionAsync(int hoursPlayed, Game game, int userId)
    {
        var (_, _, previousHours, wasNotStarted) = ApplyPlaytimeChange(game, hoursPlayed);
        // Ore inserite a mano: l'ultima sessione è adesso (con Steam la imposta la sync)
        if (hoursPlayed > previousHours) game.LastPlayedAt = DateTime.UtcNow;

        await activityService.CreatePlaytimeActivityAsync(game, hoursPlayed, previousHours, wasNotStarted, userId);
    }

    public async Task<bool> DeleteGameAsync(int userId, int gameId)
    {
        var game = await dbContext.Games.GetByIdAndUserOrThrowAsync(gameId, userId);

        await ExcludeSteamAppIdsAsync(userId, [game]);
        dbContext.Games.Remove(game);
        await dbContext.SaveChangesAsync();
        InvalidateUserStatsCache(userId);
        return true;
    }

    public async Task<int> DeleteGamesBulkAsync(int userId, List<int> gameIds)
    {
        var games = await dbContext.Games.Where(g => g.UserId == userId && gameIds.Contains(g.Id)).ToListAsync();
        if (games.Count == 0) return 0;

        await ExcludeSteamAppIdsAsync(userId, games);
        dbContext.Games.RemoveRange(games);
        await dbContext.SaveChangesAsync();
        InvalidateUserStatsCache(userId);
        return games.Count;
    }

    // Giochi Steam eliminati: la sync non li reimporta più
    private async Task ExcludeSteamAppIdsAsync(int userId, List<Game> games)
    {
        var appIds = games.Where(g => g.SteamAppId != null).Select(g => g.SteamAppId!.Value).ToList();
        if (appIds.Count == 0) return;

        var user = await dbContext.Users.FirstAsync(u => u.Id == userId);
        user.ExcludedSteamAppIds = [.. user.ExcludedSteamAppIds.Union(appIds)];
    }

    public async Task<List<GameDto>> UpdateGamesStatusBulkAsync(int userId, List<int> gameIds, string status, ActivitySource source = ActivitySource.Manual)
    {
        if (!Enum.TryParse<GameStatus>(status, out var newStatus) || !Enum.IsDefined(newStatus))
            throw new ArgumentException("Stato non valido.");

        // Chi ha già lo stato richiesto non cambia: non si carica nemmeno
        var games = await dbContext.Games
            .Where(g => g.UserId == userId && gameIds.Contains(g.Id) && g.Status != newStatus)
            .ToListAsync();

        foreach (var game in games)
            await StatusChangeFunctionAsync(status, game, userId, source);

        await dbContext.SaveChangesAsync();
        InvalidateUserStatsCache(userId);
        return mapper.Map<List<GameDto>>(games);
    }



    public async Task<PaginatedResult<InProgressGameDto>> GetInProgressGamesPaginatedAsync(int userId, PaginationQueryParameters queryParams)
    {
        var query = dbContext.Games
            .AsNoTracking()
            .Where(g => g.UserId == userId && g.Status == GameStatus.InProgress)
            .OrderByDescending(g => g.Id);

        var projectedQuery = query.Select(g => new InProgressGameDto
        {
            Id = g.Id,
            Title = g.Title,
            CoverImage = g.CoverImage,
            Platform = g.Platform,
            HoursPlayed = g.HoursPlayed,
            Rating = g.Rating,
            Genres = g.Genres
        });

        var paginatedGames = await projectedQuery.PaginateAsync(queryParams);

        var items = paginatedGames.Items.ToList();

        return new PaginatedResult<InProgressGameDto>
        {
            Items = items,
            TotalItems = paginatedGames.TotalItems,
            TotalPages = paginatedGames.TotalPages,
            CurrentPage = paginatedGames.CurrentPage,
            PageSize = paginatedGames.PageSize
        };
    }



    public async Task<int> DeleteAllGamesAsync(int userId)
    {
        var count = await dbContext.Games.Where(g => g.UserId == userId).ExecuteDeleteAsync();

        if (count > 0)
        {
            InvalidateUserStatsCache(userId);
        }
        
        return count;
    }

    private async Task<bool> CanViewReview(GameReview? review, User targetUser, int currentUserId)
    {
        if (review == null) return false;
        if (targetUser.Id == currentUserId) return true;

        var isReviewPublic = review.IsPublic ?? false;
        if (!isReviewPublic) return false;

        var areFriends = await friendshipService.AreUsersFriendsAsync(currentUserId, targetUser.Id);

        if (targetUser.PrivacySettings.IsPrivate || !targetUser.PrivacySettings.ShowDiary)
        {
            return areFriends;
        }

        return true;
    }

    public async Task<List<GameDto>> AddGamesBulkAsync(int userId, List<CreateGameDto> gamesDto, ActivitySource source = ActivitySource.Manual)
    {
        if (gamesDto == null || gamesDto.Count == 0) return [];

        var existingGames = await dbContext.Games
            .AsNoTracking()
            .Where(g => g.UserId == userId)
            .Select(g => new { g.SteamAppId, g.NormalizedTitle })
            .ToListAsync();
        var existingAppIds = existingGames.Select(g => g.SteamAppId).ToHashSet();
        var existingTitles = existingGames.Where(g => g.SteamAppId == null).Select(g => g.NormalizedTitle).ToHashSet();

        // Con l'AppID si deduplica per AppID: il titolo normalizzato confonderebbe Oblivion e Oblivion Remastered
        var gamesToProcess = gamesDto
            .Where(dto => dto.SteamAppId is int appId
                ? !existingAppIds.Contains(appId)
                : !existingTitles.Contains(GameTitleMatcher.GetFullyNormalizedTitle(dto.Title)))
            .GroupBy(dto => dto.SteamAppId?.ToString() ?? GameTitleMatcher.GetFullyNormalizedTitle(dto.Title))
            .Select(group => group.First())
            .ToList();

        if (gamesToProcess.Count == 0) return [];

        var games = mapper.Map<List<Game>>(gamesToProcess);
        var normalizedTitles = new List<string>();

        foreach (var game in games)
        {
            game.UserId = userId;
            game.NormalizedTitle = GameTitleMatcher.GetFullyNormalizedTitle(game.Title);
            normalizedTitles.Add(game.NormalizedTitle);

            SetInitialGameStatusAndDates(game);
        }

        dbContext.Games.AddRange(games);
        activityService.CreateAddGamesBulkActivity(games, userId, source);
        await dbContext.SaveChangesAsync();

        await dbContext.Wishlists
            .Where(w => w.UserId == userId && normalizedTitles.Contains(w.NormalizedTitle))
            .ExecuteDeleteAsync();

        InvalidateUserStatsCache(userId);
        return mapper.Map<List<GameDto>>(games);
    }

    public async Task UpdateGamesPlaytimeBulkAsync(int userId, List<(int GameId, int HoursPlayed)> updates, ActivitySource source = ActivitySource.Manual)
    {
        var gameIds = updates.Select(u => u.GameId).ToList();
        var games = await dbContext.Games.Where(g => g.UserId == userId && gameIds.Contains(g.Id)).ToListAsync();

        var activityUpdates = new List<(Game Game, int NewHours, int PreviousHours, bool WasNotStarted)>();

        foreach (var update in updates)
        {
            var game = games.FirstOrDefault(g => g.Id == update.GameId);
            if (game == null) continue;

            var result = ApplyPlaytimeChange(game, update.HoursPlayed);
            activityUpdates.Add(result);
        }

        await activityService.CreatePlaytimeBulkActivityAsync(activityUpdates, userId, source);
        await dbContext.SaveChangesAsync();
        InvalidateUserStatsCache(userId);
    }
    private void SetInitialGameStatusAndDates(Game game)
    {
        if (game.HoursPlayed > 0 && game.Status == GameStatus.NotStarted)
        {
            game.Status = GameStatus.InProgress;
        }

        if (game.CompletionDate == DateOnly.MinValue) game.CompletionDate = null;
        if (game.PlatinumDate == DateOnly.MinValue) game.PlatinumDate = null;
    }

    private (Game Game, int NewHours, int PreviousHours, bool WasNotStarted) ApplyPlaytimeChange(Game game, int hoursPlayed)
    {
        var previousHours = game.HoursPlayed;
        var wasNotStarted = game.Status == GameStatus.NotStarted;

        game.HoursPlayed = hoursPlayed;

        if (wasNotStarted && hoursPlayed > 0)
        {
            game.Status = GameStatus.InProgress;
        }

        return (game, hoursPlayed, previousHours, wasNotStarted);
    }

    private void InvalidateUserStatsCache(int userId)
    {
        cache.Remove($"UserStats_{userId}");
    }
}