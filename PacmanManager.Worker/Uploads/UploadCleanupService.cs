using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace PacmanManager.Worker.Uploads;

/// <summary>
/// Runs an <see cref="IUploadCleanup"/> sweep every <see cref="UploadCleanupConfig.Interval"/> for as
/// long as the Worker runs.
/// </summary>
/// <remarks>
/// <para>
/// Every Worker replica runs this service, but a sweep runs only while it holds the
/// <see cref="IUploadCleanupLock"/>, so replicas never sweep at the same time. A replica that finds the
/// lock held skips that sweep and tries again at its next tick.
/// </para>
/// <para>
/// Each sweep gets a scope of its own, and so a <c>PacmanManagerDbContext</c> of its own. A sweep that
/// fails is logged and the next one runs on schedule: a database that is briefly unreachable must not
/// stop the Worker.
/// </para>
/// </remarks>
/// <param name="scopeFactory">Creates the scope each sweep runs in.</param>
/// <param name="sweepLock">Keeps two replicas from sweeping at once.</param>
/// <param name="timeProvider">Drives the timer.</param>
/// <param name="config">The interval between sweeps.</param>
/// <param name="logger">Records each sweep's outcome.</param>
public class UploadCleanupService(
    IServiceScopeFactory scopeFactory,
    IUploadCleanupLock sweepLock,
    TimeProvider timeProvider,
    IOptions<UploadCleanupConfig> config,
    ILogger<UploadCleanupService> logger) : BackgroundService
{
    /// <inheritdoc/>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(config.Value.Interval, timeProvider);

        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                await RunOnceAsync(stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // The Worker is stopping.
        }
    }

    /// <summary>
    /// Runs one sweep in a scope of its own if no other replica is sweeping, logging rather than
    /// throwing if it fails.
    /// </summary>
    /// <param name="cancellationToken">Cancels the sweep.</param>
    internal async Task RunOnceAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using var held = await sweepLock.TryAcquireAsync(cancellationToken);
            if (held is null)
            {
                logger.LogDebug("Another Worker replica is cleaning up uploads; skipping this sweep");
                return;
            }

            await using var scope = scopeFactory.CreateAsyncScope();
            var cleanup = scope.ServiceProvider.GetRequiredService<IUploadCleanup>();
            var deleted = await cleanup.RunAsync(cancellationToken);
            logger.LogInformation("Upload cleanup deleted {Count} abandoned upload(s)", deleted);
        }
        catch (Exception e) when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogError(e, "Upload cleanup failed; it will run again in {Interval}", config.Value.Interval);
        }
    }
}
