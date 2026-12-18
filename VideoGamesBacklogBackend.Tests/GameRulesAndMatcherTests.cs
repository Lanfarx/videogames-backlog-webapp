using VideoGamesBacklogBackend.Common.Helpers;
using VideoGamesBacklogBackend.DTOs.Steam;
using VideoGamesBacklogBackend.Entities;
using VideoGamesBacklogBackend.Services.Games;
using VideoGamesBacklogBackend.Services.Steam;

namespace VideoGamesBacklogBackend.Tests;

public class GameRulesAndMatcherTests
{
    private sealed record Candidate(int Id, string Title);

    [Fact]
    public void FindBestMatch_PrefersExactTitleOverNormalizedMatch()
    {
        var candidates = new[]
        {
            new Candidate(1, "The Elder Scrolls IV: Oblivion Remastered"),
            new Candidate(2, "The Elder Scrolls IV: Oblivion")
        };

        var target = "The Elder Scrolls IV: Oblivion";
        var match = GameTitleMatcher.FindBestMatch(
            candidates,
            c => c.Title,
            target,
            GameTitleMatcher.GetFullyNormalizedTitle(target));

        Assert.NotNull(match);
        Assert.Equal(2, match.Id);
    }

    [Fact]
    public void FindBestMatch_ReturnsNullWhenNormalizedMatchIsAmbiguous()
    {
        var candidates = new[]
        {
            new Candidate(1, "Oblivion"),
            new Candidate(2, "Oblivion Remastered")
        };

        var target = "Oblivion HD";
        var match = GameTitleMatcher.FindBestMatch(
            candidates,
            c => c.Title,
            target,
            GameTitleMatcher.GetFullyNormalizedTitle(target));

        Assert.Null(match);
    }

    [Fact]
    public void IsDuplicate_UsesAppIdWhenPresentAndManualTitlesOnlyWhenAbsent()
    {
        var existingAppIds = new HashSet<int> { 22330 };
        var manualTitles = new HashSet<string> { "hollow knight" };

        Assert.True(GameTitleMatcher.IsDuplicate(22330, "other", existingAppIds, manualTitles));
        Assert.False(GameTitleMatcher.IsDuplicate(2623190, "elder scrolls 4 oblivion", existingAppIds, manualTitles));
        Assert.True(GameTitleMatcher.IsDuplicate(null, "hollow knight", existingAppIds, manualTitles));
        Assert.False(GameTitleMatcher.IsDuplicate(null, "celeste", existingAppIds, manualTitles));
    }

    [Fact]
    public void ApplyStatusTransition_HandlesCompletedPlatinumAndReopenedDates()
    {
        var today = new DateOnly(2026, 12, 18);
        var platinumDay = new DateOnly(2026, 12, 10);
        var game = new Game { Status = GameStatus.InProgress, PlatinumDate = platinumDay };

        var (platChanged, prev) = GameRules.ApplyStatusTransition(game, GameStatus.Platinum, today);
        Assert.True(platChanged);
        Assert.Equal(GameStatus.InProgress, prev);
        Assert.Equal(platinumDay, game.PlatinumDate);
        Assert.Equal(platinumDay, game.CompletionDate);

        var (compChanged, _) = GameRules.ApplyStatusTransition(game, GameStatus.Completed, today);
        Assert.True(compChanged);
        Assert.Equal(today, game.CompletionDate);
        Assert.Null(game.PlatinumDate);

        var (reopenChanged, _) = GameRules.ApplyStatusTransition(game, GameStatus.InProgress, today);
        Assert.True(reopenChanged);
        Assert.Null(game.CompletionDate);
        Assert.Null(game.PlatinumDate);
    }

    [Fact]
    public void NextStatus_RespectsPlatinumPriorityAbandonThresholdAndCompletedLock()
    {
        var now = new DateTime(2026, 12, 18, 12, 0, 0, DateTimeKind.Utc);

        var platGame = new Game { Status = GameStatus.InProgress, AchievementsTotal = 10, AchievementsUnlocked = 10 };
        Assert.Equal(GameStatus.Platinum, SteamService.NextStatus(platGame, false, now));

        var completedGame = new Game { Status = GameStatus.Completed, LastPlayedAt = now.AddDays(-60) };
        Assert.Null(SteamService.NextStatus(completedGame, true, now));

        var staleGame = new Game { Status = GameStatus.InProgress, LastPlayedAt = now.AddDays(-31) };
        Assert.Equal(GameStatus.Abandoned, SteamService.NextStatus(staleGame, false, now));

        var resumedGame = new Game { Status = GameStatus.Abandoned, LastPlayedAt = now.AddDays(-60) };
        Assert.Equal(GameStatus.InProgress, SteamService.NextStatus(resumedGame, true, now));
    }

    [Fact]
    public void BuildCandidates_FiltersLibraryAndSeparatesIgnored()
    {
        var now = new DateTime(2026, 12, 18, 12, 0, 0, DateTimeKind.Utc);
        var owned = new List<SteamGame>
        {
            new() { Appid = 1, Name = "Owned By AppId", PlaytimeForever = 120 },
            new() { Appid = 2, Name = "Manual Match", PlaytimeForever = 60 },
            new() { Appid = 3, Name = "Ignored Game", PlaytimeForever = 180 },
            new() { Appid = 4, Name = "Fresh Candidate", PlaytimeForever = 90, RtimeLastPlayed = new DateTimeOffset(now.AddDays(-2)).ToUnixTimeSeconds() }
        };

        var existingAppIds = new HashSet<int> { 1 };
        var existingManualTitles = new HashSet<string> { "manual match" };
        var excluded = new HashSet<int> { 3 };

        var active = SteamService.BuildCandidates(owned, existingAppIds, existingManualTitles, excluded, ignored: false, now);
        var ignored = SteamService.BuildCandidates(owned, existingAppIds, existingManualTitles, excluded, ignored: true, now);

        var candidate = Assert.Single(active);
        Assert.Equal(4, candidate.AppId);
        Assert.Equal("InProgress", candidate.SuggestedStatus);

        var ignoredCandidate = Assert.Single(ignored);
        Assert.Equal(3, ignoredCandidate.AppId);
    }
}
