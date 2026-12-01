namespace PacmanManager.Worker.Uploads;

/// <summary>
/// Removes abandoned uploads: files in the upload directory that are old enough and that no live
/// publish job will read.
/// </summary>
public interface IUploadCleanup
{
    /// <summary>
    /// Runs one sweep of the upload directory.
    /// </summary>
    /// <remarks>
    /// Deletes each file in the directory that is older than <see cref="UploadCleanupConfig.MinimumAge"/>
    /// and is not the <c>PackageFilePath</c> of a <c>Pending</c> or <c>Running</c> publish job. A file
    /// that cannot be read or deleted is logged and skipped; a directory that does not exist is an
    /// empty sweep.
    /// </remarks>
    /// <param name="cancellationToken">Cancels the sweep.</param>
    /// <returns>The number of files deleted.</returns>
    Task<int> RunAsync(CancellationToken cancellationToken);
}
