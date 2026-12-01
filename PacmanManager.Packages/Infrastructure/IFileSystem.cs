namespace PacmanManager.Packages.Infrastructure;

/// <summary>
/// Defines the operations for interacting with the file system.
/// </summary>
/// <remarks>
/// Everything that touches the disk goes through this interface, so that the services which write,
/// move and remove package files stay unit testable without a real file system underneath them.
/// </remarks>
public interface IFileSystem
{
    /// <summary>
    /// Determines whether the specified file exists.
    /// </summary>
    /// <param name="path">The path to the file.</param>
    /// <returns>True if the file exists; otherwise, false.</returns>
    bool Exists(string path);

    /// <summary>
    /// Determines whether the specified directory exists.
    /// </summary>
    /// <param name="path">The path to the directory.</param>
    /// <returns>True if the directory exists; otherwise, false.</returns>
    bool DirectoryExists(string path);

    /// <summary>
    /// The files directly inside a directory, not those in its subdirectories.
    /// </summary>
    /// <param name="path">The directory to list.</param>
    /// <returns>The full path of each file.</returns>
    /// <exception cref="DirectoryNotFoundException">The directory does not exist.</exception>
    IEnumerable<string> EnumerateFiles(string path);

    /// <summary>
    /// Deletes the specified file.
    /// </summary>
    /// <param name="path">The path to the file to be deleted.</param>
    void Delete(string path);

    /// <summary>
    /// Opens a file for reading.
    /// </summary>
    /// <param name="path">The path to the file.</param>
    /// <returns>A <see cref="Stream"/> object to read from the file.</returns>
    Stream OpenRead(string path);

    /// <summary>
    /// When the specified file was last written, in UTC.
    /// </summary>
    /// <remarks>
    /// Read from the file system rather than from a stream opened over the file, so that a service
    /// answering a conditional request can be exercised with nothing but a mock of this interface.
    /// </remarks>
    /// <param name="path">The path to the file.</param>
    /// <returns>The file's last write time, with a zero offset.</returns>
    /// <exception cref="FileNotFoundException">The file does not exist.</exception>
    DateTimeOffset GetLastWriteTimeUtc(string path);

    /// <summary>
    /// Creates a file for writing, truncating it if it already exists.
    /// </summary>
    /// <param name="path">The path to the file.</param>
    /// <returns>A writable <see cref="Stream"/> positioned at the start of the file.</returns>
    Stream OpenWrite(string path);

    /// <summary>
    /// Moves a file to a new location.
    /// </summary>
    /// <param name="sourcePath">The file to move.</param>
    /// <param name="destinationPath">The path to move it to.</param>
    /// <param name="overwrite">Whether an existing file at <paramref name="destinationPath"/> may be replaced.</param>
    void Move(string sourcePath, string destinationPath, bool overwrite = false);

    /// <summary>
    /// Copies a file to a new location, leaving the original where it is.
    /// </summary>
    /// <param name="sourcePath">The file to copy.</param>
    /// <param name="destinationPath">The path to copy it to.</param>
    /// <param name="overwrite">Whether an existing file at <paramref name="destinationPath"/> may be replaced.</param>
    void Copy(string sourcePath, string destinationPath, bool overwrite = false);

    /// <summary>
    /// Creates a directory and any missing parents. Succeeds when the directory already exists.
    /// </summary>
    /// <param name="path">The directory to create.</param>
    void CreateDirectory(string path);

    /// <summary>
    /// Deletes a directory together with everything beneath it. A symbolic link inside it is removed
    /// rather than followed.
    /// </summary>
    /// <param name="path">The directory to delete.</param>
    /// <exception cref="DirectoryNotFoundException">The directory does not exist.</exception>
    void DeleteDirectory(string path);
}
