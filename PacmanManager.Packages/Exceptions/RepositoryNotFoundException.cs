namespace PacmanManager.Packages.Exceptions;

/// <summary>
/// Thrown when a change names a repository that does not exist, as it may not by the time work
/// scheduled against it runs.
/// </summary>
/// <param name="repositoryId">The id of the repository that was not found.</param>
public class RepositoryNotFoundException(Guid repositoryId)
    : Exception($"Repository {repositoryId} does not exist.")
{
    /// <summary>
    /// The id of the repository that was not found.
    /// </summary>
    public Guid RepositoryId { get; } = repositoryId;
}
