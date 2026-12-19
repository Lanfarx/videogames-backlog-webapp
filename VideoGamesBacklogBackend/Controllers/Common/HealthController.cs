using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using VideoGamesBacklogBackend.Infrastructure.Data;

namespace VideoGamesBacklogBackend.Controllers.Common;

[ApiController]
[Route("api/[controller]")]
public class HealthController(ILogger<HealthController> logger) : ControllerBase
{
    [HttpGet("live")]
    public IActionResult Live() => Ok(new
    {
        status = "alive",
        timestamp = DateTime.UtcNow,
        environment = Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT") ?? "unknown"
    });

    [HttpGet]
    public async Task<IActionResult> Get([FromServices] AppDbContext context)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(HttpContext.RequestAborted);
        cts.CancelAfter(TimeSpan.FromSeconds(20));

        try
        {
            await PingDatabaseWithPoolResetAsync(context, cts.Token);

            return Ok(new
            {
                status = "healthy",
                timestamp = DateTime.UtcNow,
                database = "connected",
                environment = Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT") ?? "unknown"
            });
        }
        catch (OperationCanceledException) when (HttpContext.RequestAborted.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Health check failed");
            return StatusCode(503, new
            {
                status = "unhealthy",
                timestamp = DateTime.UtcNow,
                database = "error",
                error = ex.Message
            });
        }
    }

    private async Task PingDatabaseWithPoolResetAsync(AppDbContext context, CancellationToken cancellationToken)
    {
        try
        {
            await context.Database.ExecuteSqlRawAsync("SELECT 1", cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Initial health check DB ping failed; clearing Npgsql pool and retrying once.");
            if (context.Database.GetDbConnection() is NpgsqlConnection npgsqlConn)
            {
                NpgsqlConnection.ClearPool(npgsqlConn);
            }

            await context.Database.ExecuteSqlRawAsync("SELECT 1", cancellationToken);
        }
    }
}
