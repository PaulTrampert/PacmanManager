using Microsoft.Extensions.Logging;
using PacmanManager.Authentication;
using PacmanManager.Commands;
using PacmanManager.Entities;
using PacmanManager.Packages;
using PacmanManager.Packages.Exceptions;
using PacmanManager.Packages.Infrastructure;

namespace PacmanManager.Worker.Jobs;

/// <summary>
/// Publishes the upload a <see cref="PublishPackageCommand"/> names into its repository: the Worker's
/// side of publishing a package.
/// </summary>
/// <remarks>
/// <para>
/// The job runs as its user with unrestricted scope (<see cref="Actor.SystemFor"/>), or as
/// <see cref="Actor.System"/> when it has no user. Permissions are not checked again: they decided
/// whether the job could be scheduled, and stop mattering once it was.
/// </para>
/// <para>
/// <see cref="IPackagePublisher"/> takes the repository's lock and, under it, finds the repository,
/// reads the upload and checks its architecture and version. Each of those failing is a
/// <see cref="JobRejectedException"/>, which fails the job without a retry. The upload is copied into
/// the repository, so any other failure leaves it in place for the retry. Once the publish has
/// committed the upload is deleted; a delete that fails is logged and left to the upload cleanup.
/// </para>
/// </remarks>
/// <param name="dbContext">The context the job, and the publish, are saved through.</param>
/// <param name="publisher">Publishes the upload.</param>
/// <param name="fileSystem">Where the upload is deleted once published.</param>
/// <param name="logger">Where the handler logs.</param>
public class PublishPackageJobHandler(
    PacmanManagerDbContext dbContext,
    IPackagePublisher publisher,
    IFileSystem fileSystem,
    ILogger<PublishPackageJobHandler> logger)
    : JobTrackingHandler<PublishPackageCommand>(dbContext, logger)
{
    private readonly ILogger _logger = logger;

    /// <summary>
    /// Publishes the job's upload.
    /// </summary>
    /// <param name="job">The job's typed view.</param>
    /// <param name="cancellationToken">Cancels the publish.</param>
    /// <returns>The published package.</returns>
    /// <exception cref="JobRejectedException">
    /// The job has no user to record as the publisher, the repository no longer exists, the upload is
    /// missing or unusable, the repository does not serve its architecture, or its version is not newer
    /// than every stored build it would supersede.
    /// </exception>
    protected override async Task<IEnumerable<AffectedEntity>> RunAsync(
        Job<PublishPackageCommand> job,
        CancellationToken cancellationToken)
    {
        var command = job.Message;
        var actor = await ActorAccessorFor(job).GetActorAsync(cancellationToken);

        // A package records the user who published it, and the System actor has none.
        var user = actor.User
                   ?? throw new JobRejectedException("The job has no user to record as the package's publisher.");

        PublishedPackage published;
        try
        {
            published = await publisher.PublishAsync(command.RepositoryId, user, command.PackageFilePath,
                cancellationToken);
        }
        catch (Exception e) when (e is RepositoryNotFoundException
                                      or PackageUploadNotFoundException
                                      or InvalidPackageException
                                      or PackageNotNewerException)
        {
            throw new JobRejectedException(e.Message, e);
        }

        DeleteUpload(job.Id, command.PackageFilePath);

        // Builds the publish superseded are not reported: they no longer exist.
        return [new AffectedEntity(JobEntityType.Package, published.Package.Id)];
    }

    /// <summary>
    /// The actor <paramref name="job"/> runs as: its user with unrestricted scope, or the System actor
    /// when it has none.
    /// </summary>
    /// <param name="job">The job.</param>
    /// <returns>An accessor supplying that actor.</returns>
    internal static FixedActorAccessor ActorAccessorFor<TMessage>(Job<TMessage> job) =>
        job.User is null ? FixedActorAccessor.System : new FixedActorAccessor(Actor.SystemFor(job.User));

    /// <summary>
    /// Deletes a published upload. The publish has committed, so a delete that fails does not fail the
    /// job; the upload cleanup removes the file later.
    /// </summary>
    private void DeleteUpload(Guid jobId, string path)
    {
        try
        {
            fileSystem.Delete(path);
        }
        catch (Exception e)
        {
            _logger.LogWarning(e, "Job {JobId} published its upload but could not delete it at {Path}.", jobId, path);
        }
    }
}
