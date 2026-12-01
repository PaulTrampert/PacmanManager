namespace PacmanManager.Packages.Exceptions;

/// <summary>
/// Thrown when the uploaded file a publish names is not on disk, as when it was already published
/// and removed, or was swept away before the publish ran.
/// </summary>
/// <param name="path">Where the upload was expected.</param>
/// <param name="innerException">The failure that showed it missing, if any.</param>
public class PackageUploadNotFoundException(string path, Exception? innerException = null)
    : Exception($"The uploaded package file {path} does not exist.", innerException)
{
    /// <summary>
    /// Where the upload was expected.
    /// </summary>
    public string Path { get; } = path;
}
