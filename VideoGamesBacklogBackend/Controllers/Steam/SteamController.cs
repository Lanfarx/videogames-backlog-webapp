using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using VideoGamesBacklogBackend.Common.Configuration;
using VideoGamesBacklogBackend.Common.Extensions;
using VideoGamesBacklogBackend.DTOs.Steam;
using VideoGamesBacklogBackend.Interfaces.Steam;
using VideoGamesBacklogBackend.Services.Steam;

namespace VideoGamesBacklogBackend.Controllers.Steam;

[ApiController]
[Route("api/[controller]")]
[Authorize]
public class SteamController(
    ISteamService steamService,
    SteamSyncCoordinator syncCoordinator,
    IOptions<SteamSettings> steamSettings) : ControllerBase
{
    private const string CronSecretHeader = "X-Cron-Secret";

    [HttpGet("games/{steamId}")]
    public async Task<ActionResult<List<SteamGame>>> GetSteamGames(string steamId, CancellationToken cancellationToken)
    {
        var games = await steamService.GetSteamGamesAsync(steamId, cancellationToken);
        return Ok(new { games });
    }

    [HttpGet("recent-games/{steamId}")]
    public async Task<ActionResult<List<RecentlyPlayedGame>>> GetRecentlyPlayedGames(string steamId, CancellationToken cancellationToken)
    {
        var games = await steamService.GetRecentlyPlayedGamesAsync(steamId, cancellationToken);
        return Ok(new { games });
    }

    [HttpPost("sync")]
    public async Task<ActionResult<SteamSyncResponse>> SyncSteamGames(CancellationToken cancellationToken) =>
        Ok(await steamService.SyncSteamGamesAsync(User.GetUserId(), cancellationToken));

    [HttpPost("sync-scheduled")]
    [AllowAnonymous]
    public ActionResult SyncScheduled()
    {
        var authError = ValidateCronSecret();
        if (authError != null) return authError;

        var started = syncCoordinator.TryStart();
        return Accepted(new
        {
            started,
            message = started ? "Sincronizzazione schedulata avviata." : "Sincronizzazione schedulata già in corso."
        });
    }

    [HttpGet("candidates")]
    public async Task<ActionResult<List<SteamCandidateDto>>> GetCandidates([FromQuery] bool ignored, CancellationToken cancellationToken) =>
        Ok(await steamService.GetCandidatesAsync(User.GetUserId(), ignored, cancellationToken));

    [HttpPost("import")]
    public async Task<ActionResult> ImportGames([FromBody] List<SteamImportItem> items, CancellationToken cancellationToken) =>
        Ok(new { count = await steamService.ImportGamesAsync(User.GetUserId(), items, cancellationToken) });

    [HttpPost("ignore")]
    public async Task<ActionResult> IgnoreGames([FromBody] List<int> appIds, CancellationToken cancellationToken)
    {
        await steamService.SetIgnoredAsync(User.GetUserId(), appIds, true, cancellationToken);
        return NoContent();
    }

    [HttpPost("restore")]
    public async Task<ActionResult> RestoreGames([FromBody] List<int> appIds, CancellationToken cancellationToken)
    {
        await steamService.SetIgnoredAsync(User.GetUserId(), appIds, false, cancellationToken);
        return NoContent();
    }

    private ActionResult? ValidateCronSecret()
    {
        var expectedSecret = steamSettings.Value.CronSecret;
        if (string.IsNullOrWhiteSpace(expectedSecret))
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { detail = "STEAM_CRON_SECRET non configurato." });
        }

        var providedSecret = Request.Headers[CronSecretHeader].ToString();
        if (string.IsNullOrEmpty(providedSecret) ||
            !CryptographicOperations.FixedTimeEquals(
                SHA256.HashData(Encoding.UTF8.GetBytes(expectedSecret)),
                SHA256.HashData(Encoding.UTF8.GetBytes(providedSecret))))
        {
            return Unauthorized(new { detail = "Secret cron non valido." });
        }

        return null;
    }
}
