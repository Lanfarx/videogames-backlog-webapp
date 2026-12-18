using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using VideoGamesBacklogBackend.Infrastructure.Data;
using VideoGamesBacklogBackend.Interfaces.Steam;

namespace VideoGamesBacklogBackend.Services.Steam;

public class SteamSyncCoordinator(
    IServiceScopeFactory scopeFactory,
    IHostApplicationLifetime appLifetime,
    ILogger<SteamSyncCoordinator> logger)
{
    private readonly ConcurrentDictionary<int, SemaphoreSlim> _userLocks = new();
    private int _isRunning;

    public async Task<T> RunWithUserLockAsync<T>(int userId, Func<CancellationToken, Task<T>> action, CancellationToken cancellationToken)
    {
        var userLock = _userLocks.GetOrAdd(userId, _ => new SemaphoreSlim(1, 1));
        await userLock.WaitAsync(cancellationToken);
        try
        {
            return await action(cancellationToken);
        }
        finally
        {
            userLock.Release();
        }
    }

    public bool TryStart()
    {
        if (Interlocked.CompareExchange(ref _isRunning, 1, 0) != 0) return false;

        _ = Task.Run(() => RunAsync(appLifetime.ApplicationStopping));
        return true;
    }

    private async Task RunAsync(CancellationToken ct)
    {
        int totalUsers = 0, syncedUsers = 0, failedUsers = 0, updatedGames = 0;

        try
        {
            List<int> userIds;
            using (var scope = scopeFactory.CreateScope())
            {
                var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                userIds = await dbContext.Users
                    .AsNoTracking()
                    .Where(u => !string.IsNullOrWhiteSpace(u.SteamId))
                    .OrderBy(u => u.Id)
                    .Select(u => u.Id)
                    .ToListAsync(ct);
            }

            totalUsers = userIds.Count;

            foreach (var userId in userIds)
            {
                if (ct.IsCancellationRequested) break;

                try
                {
                    using var userScope = scopeFactory.CreateScope();
                    var steamService = userScope.ServiceProvider.GetRequiredService<ISteamService>();
                    var response = await steamService.SyncSteamGamesAsync(userId, ct);
                    syncedUsers++;
                    updatedGames += response.UpdatedGames.Count;
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    logger.LogWarning(ex, "Errore durante la sincronizzazione Steam schedulata per utente {UserId}", userId);
                    failedUsers++;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            logger.LogInformation("Sincronizzazione schedulata Steam interrotta per arresto applicazione.");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Errore imprevisto nella sincronizzazione Steam schedulata.");
        }
        finally
        {
            logger.LogInformation(
                "Sincronizzazione schedulata Steam completata: {Synced}/{Total} utenti riusciti, {Failed} falliti, {Updated} giochi aggiornati.",
                syncedUsers,
                totalUsers,
                failedUsers,
                updatedGames);

            Interlocked.Exchange(ref _isRunning, 0);
        }
    }
}
