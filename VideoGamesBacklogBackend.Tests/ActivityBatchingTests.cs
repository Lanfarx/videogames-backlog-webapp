using Microsoft.EntityFrameworkCore;
using VideoGamesBacklogBackend.Entities;
using VideoGamesBacklogBackend.Infrastructure.Data;
using VideoGamesBacklogBackend.Services.Activities;

namespace VideoGamesBacklogBackend.Tests;

public class ActivityBatchingTests
{
    private static AppDbContext CreateDbContext()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        return new AppDbContext(options);
    }

    [Fact]
    public async Task CreatePlaytimeBulkActivityAsync_MergesWithinTwoHoursPreservingInitiatedAndRemovesZeroDelta()
    {
        await using var db = CreateDbContext();
        var service = new ActivityService(db, null!);

        var game1 = new Game { Id = 1, UserId = 7, Title = "Hades" };
        var game2 = new Game { Id = 2, UserId = 7, Title = "Celeste" };

        db.Activities.AddRange(
            new Activity
            {
                UserId = 7,
                GameId = 1,
                GameTitle = "Hades",
                Type = ActivityType.Played,
                HoursDelta = 2,
                AdditionalInfo = "iniziato - 2 ore giocate",
                Timestamp = DateTime.UtcNow.AddMinutes(-30)
            },
            new Activity
            {
                UserId = 7,
                GameId = 2,
                GameTitle = "Celeste",
                Type = ActivityType.Played,
                HoursDelta = 3,
                AdditionalInfo = "3 ore",
                Timestamp = DateTime.UtcNow.AddMinutes(-20)
            });
        await db.SaveChangesAsync();

        await service.CreatePlaytimeBulkActivityAsync(
            [(game1, 5, 2, false), (game2, 0, 3, false)],
            userId: 7,
            ActivitySource.Steam);
        await db.SaveChangesAsync();

        var remaining = await db.Activities.OrderBy(a => a.GameId).ToListAsync();
        var hades = Assert.Single(remaining);
        Assert.Equal(1, hades.GameId);
        Assert.Equal(5, hades.HoursDelta);
        Assert.Equal("iniziato - 5 ore giocate", hades.AdditionalInfo);
    }

    [Fact]
    public async Task CreateStatusChangeBulkActivityAsync_DeduplicatesWithinTwoHoursAndSkipsNonDiaryTransitions()
    {
        await using var db = CreateDbContext();
        var service = new ActivityService(db, null!);

        var completedGame = new Game { Id = 10, UserId = 7, Title = "Elden Ring" };
        var ignoredGame = new Game { Id = 11, UserId = 7, Title = "Portal" };

        db.Activities.Add(new Activity
        {
            UserId = 7,
            GameId = 10,
            GameTitle = "Elden Ring",
            Type = ActivityType.Completed,
            Timestamp = DateTime.UtcNow.AddMinutes(-45)
        });
        await db.SaveChangesAsync();

        await service.CreateStatusChangeBulkActivityAsync(
            [
                (completedGame, GameStatus.Completed, "InProgress"),
                (ignoredGame, GameStatus.NotStarted, "InProgress"),
                (ignoredGame, GameStatus.InProgress, "NotStarted")
            ],
            userId: 7,
            ActivitySource.Manual);
        await db.SaveChangesAsync();

        var activities = await db.Activities.ToListAsync();
        Assert.Single(activities);
        Assert.Equal(ActivityType.Completed, activities[0].Type);
    }

    [Fact]
    public async Task CreatePlaytimeBulkActivityAsync_UsesLastPlayedAtForSteamAndNowForManual()
    {
        await using var db = CreateDbContext();
        var service = new ActivityService(db, null!);

        var steamPlayedAt = DateTime.UtcNow.Date.AddDays(-1).AddHours(21).AddMinutes(30);
        var steamGameNew = new Game { Id = 20, UserId = 7, Title = "Balatro", LastPlayedAt = steamPlayedAt };
        var steamGameMerge = new Game { Id = 21, UserId = 7, Title = "Slay the Spire", LastPlayedAt = steamPlayedAt };
        var manualGame = new Game { Id = 22, UserId = 7, Title = "Tunic", LastPlayedAt = steamPlayedAt };

        db.Activities.Add(new Activity
        {
            UserId = 7,
            GameId = 21,
            GameTitle = "Slay the Spire",
            Type = ActivityType.Played,
            HoursDelta = 1,
            AdditionalInfo = "1 ore",
            Timestamp = steamPlayedAt.AddHours(-1)
        });
        await db.SaveChangesAsync();

        var beforeManual = DateTime.UtcNow;
        await service.CreatePlaytimeBulkActivityAsync(
            [(steamGameNew, 3, 1, false), (steamGameMerge, 4, 2, false)],
            userId: 7,
            ActivitySource.Steam);
        await service.CreatePlaytimeBulkActivityAsync(
            [(manualGame, 2, 1, false)],
            userId: 7,
            ActivitySource.Manual);
        await db.SaveChangesAsync();

        var byGame = await db.Activities.ToDictionaryAsync(a => a.GameId!.Value);
        Assert.Equal(steamPlayedAt, byGame[20].Timestamp);
        Assert.Equal(2, byGame[20].HoursDelta);

        Assert.Equal(steamPlayedAt, byGame[21].Timestamp);
        Assert.Equal(3, byGame[21].HoursDelta);

        Assert.True(byGame[22].Timestamp >= beforeManual);
    }
}
