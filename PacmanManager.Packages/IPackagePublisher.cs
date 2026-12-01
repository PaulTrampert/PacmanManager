using PacmanManager.CliTools;
using PacmanManager.Entities;
using PacmanManager.Packages.Exceptions;

namespace PacmanManager.Packages;

/// <summary>
/// Publishes packages into a repository and removes them from it: the file in the repository
/// tree, the entries <c>repo-add</c> and <c>repo-remove</c> keep in its databases, and the package
/// rows, kept in step with one another.
/// </summary>
/// <remarks>
/// <para>
/// <b>No permission is checked here.</b> The caller decides whether the change may be made, against
/// whatever actor it runs as, and hands over a repository it has already authorized: RepoHost's
/// <c>PackageService</c> asks <see cref="Authorization.PackageAccessPolicy"/> first, and a
/// background job is authorized when it is scheduled.
/// </para>
/// <para>
/// Each change takes the repository's <see cref="Infrastructure.IRepositoryDatabaseLock"/> and holds
/// it across the side effects and the commit, so it is serialized with every other change to the
/// same repository, in any process.
/// </para>
/// </remarks>
public interface IPackagePublisher
{
    /// <summary>
    /// Publishes <paramref name="upload"/> into <paramref name="repository"/>, replacing whichever
    /// builds of the same name it supersedes.
    /// </summary>
    /// <param name="repository">
    /// The repository published into, tracked by the same <see cref="PacmanManagerDbContext"/> this
    /// publisher commits with, since its <c>UpdatedAt</c> moves with its contents.
    /// </param>
    /// <param name="publisher">The user recorded as the package's publisher.</param>
    /// <param name="upload">
    /// The received file. It is copied into the repository tree, never moved, so it is still in place
    /// afterwards whether the publish committed or failed, and discarding it is the caller's.
    /// </param>
    /// <param name="cancellationToken">Cancels the publish. A cancelled publish still undoes what it did.</param>
    /// <returns>The package as committed, and whether it is new to the repository.</returns>
    /// <exception cref="UnreadablePackageException">libalpm could not read the file as a package.</exception>
    /// <exception cref="PackageArchitectureMismatchException">The repository does not serve the package's architecture.</exception>
    /// <exception cref="UnsupportedPackageCompressionException">The file is not in an allowed compression format.</exception>
    /// <exception cref="InvalidPackageMetadataException">The package's metadata could not name a file.</exception>
    /// <exception cref="PackageNotNewerException">A build it would supersede is the same version or newer.</exception>
    /// <exception cref="CliToolFailedException"><c>repo-add</c> or <c>repo-remove</c> failed, and nothing was published.</exception>
    Task<PublishedPackage> PublishAsync(
        PacmanRepository repository,
        User publisher,
        PackageUpload upload,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Checks that the file at <paramref name="uploadPath"/> could be published into
    /// <paramref name="repository"/>, by the same rules publishing applies, without publishing it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// It rejects what publishing would reject before running a tool: a file libalpm cannot read, one
    /// whose compression or metadata cannot name a stored file, an architecture the repository does
    /// not serve, and a version that is not newer than every stored build it would supersede.
    /// </para>
    /// <para>
    /// It does not take the repository's lock, so its answer about the version can be overtaken by
    /// another publish before the upload is published. Publishing checks again under the lock: a
    /// version this lets through may still be rejected then, but one valid now is never rejected here.
    /// </para>
    /// </remarks>
    /// <param name="repository">The repository the upload is for.</param>
    /// <param name="uploadPath">The received file. It is only read.</param>
    /// <param name="cancellationToken">Cancels the check.</param>
    /// <returns>A task that completes when the upload has passed every check.</returns>
    /// <exception cref="UnreadablePackageException">libalpm could not read the file as a package.</exception>
    /// <exception cref="PackageArchitectureMismatchException">The repository does not serve the package's architecture.</exception>
    /// <exception cref="UnsupportedPackageCompressionException">The file is not in an allowed compression format.</exception>
    /// <exception cref="InvalidPackageMetadataException">The package's metadata could not name a file.</exception>
    /// <exception cref="PackageNotNewerException">A build it would supersede is the same version or newer.</exception>
    Task ValidateAsync(PacmanRepository repository, string uploadPath, CancellationToken cancellationToken = default);

    /// <summary>
    /// Publishes the file at <paramref name="uploadPath"/> into the repository
    /// <paramref name="repositoryId"/> names, as <see cref="PublishAsync(PacmanRepository,User,PackageUpload,CancellationToken)"/>
    /// does, for a caller that holds only ids: work scheduled earlier, which runs after either may
    /// have gone.
    /// </summary>
    /// <remarks>
    /// The repository is loaded, and the upload measured, under the repository's lock, so that every
    /// check the publish makes is made under it.
    /// </remarks>
    /// <param name="repositoryId">The repository to publish into.</param>
    /// <param name="publisher">
    /// The user recorded as the package's publisher, tracked by the same
    /// <see cref="PacmanManagerDbContext"/> this publisher commits with.
    /// </param>
    /// <param name="uploadPath">
    /// The received file. It is copied, never moved, so it is still in place afterwards, and
    /// discarding it is the caller's.
    /// </param>
    /// <param name="cancellationToken">Cancels the publish. A cancelled publish still undoes what it did.</param>
    /// <returns>The package as committed, and whether it is new to the repository.</returns>
    /// <exception cref="RepositoryNotFoundException">The repository does not exist.</exception>
    /// <exception cref="PackageUploadNotFoundException">There is no file at <paramref name="uploadPath"/>.</exception>
    /// <exception cref="UnreadablePackageException">libalpm could not read the file as a package.</exception>
    /// <exception cref="PackageArchitectureMismatchException">The repository does not serve the package's architecture.</exception>
    /// <exception cref="UnsupportedPackageCompressionException">The file is not in an allowed compression format.</exception>
    /// <exception cref="InvalidPackageMetadataException">The package's metadata could not name a file.</exception>
    /// <exception cref="PackageNotNewerException">A build it would supersede is the same version or newer.</exception>
    /// <exception cref="CliToolFailedException"><c>repo-add</c> or <c>repo-remove</c> failed, and nothing was published.</exception>
    Task<PublishedPackage> PublishAsync(
        Guid repositoryId,
        User publisher,
        string uploadPath,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Removes <paramref name="package"/> from <paramref name="repository"/>: its entry from every
    /// database that lists it, its row, and then its file.
    /// </summary>
    /// <param name="repository">
    /// The package's repository, tracked by the same <see cref="PacmanManagerDbContext"/> this
    /// publisher commits with.
    /// </param>
    /// <param name="package">The package to remove, tracked by the same context.</param>
    /// <param name="cancellationToken">Cancels the removal. A cancelled removal still undoes what it did.</param>
    /// <returns>A task that completes once the removal has committed.</returns>
    /// <exception cref="CliToolFailedException"><c>repo-remove</c> failed, and nothing was removed.</exception>
    Task RemoveAsync(PacmanRepository repository, PacmanPackage package, CancellationToken cancellationToken = default);
}
