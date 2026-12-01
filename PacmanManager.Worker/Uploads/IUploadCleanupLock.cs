namespace PacmanManager.Worker.Uploads;

/// <summary>
/// Makes sure only one Worker replica sweeps the upload directory at a time.
/// </summary>
public interface IUploadCleanupLock
{
    /// <summary>
    /// Takes the lock if no other replica holds it, without waiting.
    /// </summary>
    /// <param name="cancellationToken">Cancels the attempt.</param>
    /// <returns>
    /// A handle that releases the lock when disposed, or <c>null</c> if another replica holds it and
    /// this sweep should be skipped.
    /// </returns>
    Task<IAsyncDisposable?> TryAcquireAsync(CancellationToken cancellationToken);
}
