using PacmanManager.RepoHost.Models;

namespace PacmanManager.RepoHost.Services;

/// <summary>
/// Schedules off-request work: records a <see cref="Entities.Job"/> for a command and sends the
/// command to the Worker, as one commit.
/// </summary>
/// <remarks>
/// <para>
/// The job row and the sent message are committed together, so neither ever exists without the
/// other: a job never waits <c>Pending</c> for a message that was never sent, and the Worker never
/// receives a message whose job does not exist.
/// </para>
/// <para>
/// It checks no permissions. Its caller decides whether the actor may schedule the work, and names
/// the user the job is recorded against.
/// </para>
/// </remarks>
public interface IJobScheduler
{
    /// <summary>
    /// Records a <c>Pending</c> job holding <paramref name="message"/> and sends the message, with
    /// the job's id in its envelope, once both have committed.
    /// </summary>
    /// <param name="message">The command the job runs.</param>
    /// <param name="userId">
    /// The user scheduling the job, who may see and delete it and whom it runs as; <c>null</c> for the
    /// <c>System</c> actor.
    /// </param>
    /// <param name="affectedEntities">The entities the job is already known to act on.</param>
    /// <param name="cancellationToken">Cancels the commit.</param>
    /// <typeparam name="TMessage">The command type.</typeparam>
    /// <returns>The job as committed, with its affected entities.</returns>
    Task<Entities.Job> ScheduleAsync<TMessage>(
        TMessage message,
        Guid? userId,
        IReadOnlyCollection<AffectedEntity> affectedEntities,
        CancellationToken cancellationToken = default)
        where TMessage : notnull;
}
