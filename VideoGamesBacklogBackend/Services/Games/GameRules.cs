using VideoGamesBacklogBackend.Entities;

namespace VideoGamesBacklogBackend.Services.Games;

internal static class GameRules
{
    public const string UnknownMetadata = "Sconosciuto";
    public const string PlaceholderCover = "/placeholder.svg";

    public static string UserStatsCacheKey(int userId) => $"UserStats_{userId}";

    public static bool TryParseStatus(string? status, out GameStatus parsed) =>
        Enum.TryParse(status, out parsed) && Enum.IsDefined(parsed);

    public static (bool Changed, GameStatus PreviousStatus) ApplyStatusTransition(Game game, GameStatus newStatus, DateOnly today)
    {
        var previousStatus = game.Status;
        if (newStatus == previousStatus)
            return (false, previousStatus);

        game.Status = newStatus;

        switch (newStatus)
        {
            case GameStatus.Completed:
                game.CompletionDate = today;
                game.PlatinumDate = null;
                break;
            case GameStatus.Platinum:
                game.PlatinumDate ??= today;
                game.CompletionDate ??= game.PlatinumDate;
                break;
            default:
                if (previousStatus is GameStatus.Completed or GameStatus.Platinum)
                {
                    game.CompletionDate = null;
                    game.PlatinumDate = null;
                }
                break;
        }

        return (true, previousStatus);
    }

    public static (Game Game, int NewHours, int PreviousHours, bool WasNotStarted) ApplyPlaytimeChange(Game game, int hoursPlayed)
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

    public static void NormalizeInitialStatusAndDates(Game game)
    {
        if (game.HoursPlayed > 0 && game.Status == GameStatus.NotStarted)
        {
            game.Status = GameStatus.InProgress;
        }

        if (game.CompletionDate == DateOnly.MinValue) game.CompletionDate = null;
        if (game.PlatinumDate == DateOnly.MinValue) game.PlatinumDate = null;
    }
}
