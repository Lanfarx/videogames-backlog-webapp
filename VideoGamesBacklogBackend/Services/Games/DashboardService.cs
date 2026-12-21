using JetBrains.Annotations;
using Microsoft.EntityFrameworkCore;
using VideoGamesBacklogBackend.DTOs.Games;
using VideoGamesBacklogBackend.Entities;
using VideoGamesBacklogBackend.Infrastructure.Data;
using VideoGamesBacklogBackend.Interfaces.Games;

namespace VideoGamesBacklogBackend.Services.Games;

// Serie storiche della dashboard che non si possono ricavare dai soli giochi in memoria nel client
[UsedImplicitly]
public class DashboardService(AppDbContext dbContext) : IDashboardService
{
    private const int MonthsShown = 12;
    private const int DaysShown = 365;
    private const int TopGamesPerDay = 3;

    internal sealed record PlayedSession(DateTime Timestamp, int HoursDelta, string GameTitle);

    public async Task<DashboardDto> GetDashboardAsync(int userId)
    {
        var now = DateTime.UtcNow;
        var thisMonth = new DateTime(now.Year, now.Month, 1, 0, 0, 0, DateTimeKind.Utc);
        var months = Enumerable.Range(0, MonthsShown).Select(i => thisMonth.AddMonths(i - MonthsShown + 1)).ToList();
        var daysFrom = now.Date.AddDays(1 - DaysShown);
        var earliest = months[0] < daysFrom ? months[0] : daysFrom;

        var sessions = await dbContext.Activities
            .AsNoTracking()
            .Where(a => a.Type == ActivityType.Played && a.UserId == userId && a.Timestamp >= earliest)
            .Select(a => new PlayedSession(a.Timestamp, a.HoursDelta, a.GameTitle))
            .ToListAsync();

        return new DashboardDto
        {
            HoursPerMonth = BuildHoursPerMonth(sessions, months),
            BacklogTrend = await GetBacklogTrendAsync(userId, months),
            HoursPerDay = BuildHoursPerDay(sessions, daysFrom)
        };
    }

    internal static List<MonthValueDto> BuildHoursPerMonth(IReadOnlyList<PlayedSession> sessions, IReadOnlyList<DateTime> months)
    {
        var firstMonth = months[0];
        // Le correzioni al ribasso possono rendere negativo un mese: non è un dato da mostrare
        return months
            .Select(m => new MonthValueDto(FormatMonth(m),
                Math.Max(0, sessions
                    .Where(s => s.Timestamp >= firstMonth && s.Timestamp.Year == m.Year && s.Timestamp.Month == m.Month)
                    .Sum(s => s.HoursDelta))))
            .ToList();
    }

    // Ore per giorno dalle sessioni registrate: i giorni senza ore non compaiono.
    // Le ore Steam usano LastPlayedAt (rtime_last_played) quando disponibile, altrimenti il momento della sync (es. F2P solo nei recenti).
    internal static List<DayValueDto> BuildHoursPerDay(IReadOnlyList<PlayedSession> sessions, DateTime from) =>
        sessions
            .Where(s => s.Timestamp >= from && s.HoursDelta > 0)
            .GroupBy(s => s.Timestamp.Date)
            .OrderBy(g => g.Key)
            .Select(g =>
            {
                var byGame = g
                    .GroupBy(s => s.GameTitle)
                    .Select(gg => new DayGameDto(gg.Key, gg.Sum(x => x.HoursDelta)))
                    .OrderByDescending(x => x.Hours)
                    .ThenBy(x => x.Title)
                    .ToList();
                return new DayValueDto(
                    g.Key.ToString("yyyy-MM-dd"),
                    g.Sum(s => s.HoursDelta),
                    byGame.Take(TopGamesPerDay).ToList(),
                    Math.Max(0, byGame.Count - TopGamesPerDay));
            })
            .ToList();

    // Giochi da iniziare a fine mese: entrati in libreria entro quella data e non ancora iniziati.
    // L'inizio è la prima attività non "Added"; chi non è più da iniziare e non ha attività conta come iniziato al suo ingresso.
    // Approssimato: i giochi eliminati non compaiono nella storia.
    private async Task<List<MonthValueDto>> GetBacklogTrendAsync(int userId, List<DateTime> months)
    {
        var games = await dbContext.Games
            .AsNoTracking()
            .Where(g => g.UserId == userId)
            .Select(g => new { g.Id, g.Status, g.PurchaseDate, g.AddedAt })
            .ToListAsync();
        var firstStarts = await dbContext.Activities
            .AsNoTracking()
            .Where(a => a.Type != ActivityType.Added && a.UserId == userId && a.GameId != null) // null = gioco eliminato
            .GroupBy(a => a.GameId!.Value)
            .Select(g => new { GameId = g.Key, Start = g.Min(a => a.Timestamp) })
            .ToDictionaryAsync(x => x.GameId, x => x.Start);

        var timeline = games.Select(g =>
        {
            var entry = g.PurchaseDate?.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc) ?? g.AddedAt;
            DateTime? start = g.Status == GameStatus.NotStarted ? null : firstStarts.GetValueOrDefault(g.Id, entry);
            return (Entry: entry, Start: start);
        }).ToList();

        return months
            .Select(m =>
            {
                var monthEnd = m.AddMonths(1);
                return new MonthValueDto(FormatMonth(m), timeline.Count(t => t.Entry < monthEnd && (t.Start == null || t.Start >= monthEnd)));
            })
            .ToList();
    }

    private static string FormatMonth(DateTime month) => month.ToString("yyyy-MM");
}
