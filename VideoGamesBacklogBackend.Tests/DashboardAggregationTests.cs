using VideoGamesBacklogBackend.Services.Games;

namespace VideoGamesBacklogBackend.Tests;

public class DashboardAggregationTests
{
    [Fact]
    public void HoursBuilders_KeepNegativeAdjustmentsInMonthlyClampedToZeroWhileDayIgnoresNegatives()
    {
        var months = new List<DateTime>
        {
            new(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc),
            new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc)
        };

        var sessions = new List<DashboardService.PlayedSession>
        {
            new(new DateTime(2026, 11, 10, 12, 0, 0, DateTimeKind.Utc), -4, "Game A"),
            new(new DateTime(2026, 12, 15, 10, 0, 0, DateTimeKind.Utc), 5, "Game A"),
            new(new DateTime(2026, 12, 15, 11, 0, 0, DateTimeKind.Utc), -2, "Game A"),
            new(new DateTime(2026, 12, 15, 12, 0, 0, DateTimeKind.Utc), 4, "Game B"),
            new(new DateTime(2026, 12, 15, 13, 0, 0, DateTimeKind.Utc), 3, "Game C"),
            new(new DateTime(2026, 12, 15, 14, 0, 0, DateTimeKind.Utc), 1, "Game D")
        };

        var monthly = DashboardService.BuildHoursPerMonth(sessions, months);
        Assert.Equal("2026-11", monthly[0].Month);
        Assert.Equal(0, monthly[0].Value);
        Assert.Equal("2026-12", monthly[1].Month);
        Assert.Equal(11, monthly[1].Value);

        var daily = DashboardService.BuildHoursPerDay(sessions, new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc));
        var dec15 = Assert.Single(daily);
        Assert.Equal("2026-12-15", dec15.Date);
        Assert.Equal(13, dec15.Value);
        Assert.Equal(3, dec15.TopGames.Count);
        Assert.Equal("Game A", dec15.TopGames[0].Title);
        Assert.Equal(5, dec15.TopGames[0].Hours);
        Assert.Equal(1, dec15.OtherGamesCount);
    }
}
