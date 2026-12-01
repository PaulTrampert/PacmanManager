using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PacmanManager.Commands;
using PacmanManager.Entities;
using PacmanManager.Packages.Infrastructure;

namespace PacmanManager.Worker.Uploads;

/// <summary>
/// The default <see cref="IUploadCleanup"/>, sweeping <see cref="IPackagePathResolver.GetUploadDirectory"/>.
/// </summary>
/// <param name="dbContext">Where the publish jobs are read from.</param>
/// <param name="fileSystem">Lists, dates and deletes the uploads.</param>
/// <param name="pathResolver">Supplies the upload directory.</param>
/// <param name="timeProvider">Supplies the time an upload's age is measured from.</param>
/// <param name="config">The minimum age an upload must reach before it may be deleted.</param>
/// <param name="logger">Records what each sweep deleted and what it could not.</param>
public class UploadCleanup(
    PacmanManagerDbContext dbContext,
    IFileSystem fileSystem,
    IPackagePathResolver pathResolver,
    TimeProvider timeProvider,
    IOptions<UploadCleanupConfig> config,
    ILogger<UploadCleanup> logger) : IUploadCleanup
{
    /// <inheritdoc/>
    public async Task<int> RunAsync(CancellationToken cancellationToken)
    {
        var directory = pathResolver.GetUploadDirectory();
        if (!fileSystem.DirectoryExists(directory))
        {
            logger.LogDebug("Upload directory {Directory} does not exist; nothing to clean up", directory);
            return 0;
        }

        var liveUploads = await LoadLiveUploadsAsync(cancellationToken);
        var cutoff = timeProvider.GetUtcNow() - config.Value.MinimumAge;
        var deleted = 0;

        foreach (var path in fileSystem.EnumerateFiles(directory))
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (liveUploads.Contains(path))
            {
                continue;
            }

            try
            {
                if (fileSystem.GetLastWriteTimeUtc(path) >= cutoff)
                {
                    continue;
                }

                fileSystem.Delete(path);
                deleted++;
                logger.LogInformation("Deleted abandoned upload {Path}", path);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(e, "Could not delete abandoned upload {Path}", path);
            }
        }

        return deleted;
    }

    /// <summary>
    /// The upload paths of every publish job that may still read its upload: those that are
    /// <see cref="JobState.Pending"/> or <see cref="JobState.Running"/>.
    /// </summary>
    private async Task<HashSet<string>> LoadLiveUploadsAsync(CancellationToken cancellationToken)
    {
        var messageType = Job.MessageTypeOf<PublishPackageCommand>();
        var jobs = await dbContext.Jobs
            .AsNoTracking()
            .Where(j => j.MessageType == messageType
                        && (j.State == JobState.Pending || j.State == JobState.Running))
            .ToListAsync(cancellationToken);

        return jobs
            .Select(j => j.As<PublishPackageCommand>().Message.PackageFilePath)
            .ToHashSet(StringComparer.Ordinal);
    }
}
