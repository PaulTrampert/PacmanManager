using PacmanManager.Entities;

namespace PacmanManager.RepoHost.Exceptions;

/// <summary>
/// Thrown when the current actor tries to delete a job of their own that has not finished: one still
/// <see cref="JobState.Pending"/> or <see cref="JobState.Running"/>.
/// </summary>
/// <remarks>
/// Only ever raised for a job the actor may see, so its message may name the job and its state.
/// </remarks>
/// <param name="jobId">The job the actor tried to delete.</param>
/// <param name="state">The state the job was in.</param>
public class JobNotFinishedException(Guid jobId, JobState state)
    : InvalidOperationException($"Job '{jobId}' is {state}; only a Completed or Failed job may be deleted.")
{
    /// <summary>
    /// The job the actor tried to delete.
    /// </summary>
    public Guid JobId { get; } = jobId;

    /// <summary>
    /// The state the job was in.
    /// </summary>
    public JobState State { get; } = state;
}
