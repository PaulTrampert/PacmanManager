using PacmanManager.Commands;
using PacmanManager.Entities;
using PacmanManager.RepoHost.Models;
using Wolverine;
using Wolverine.EntityFrameworkCore;

namespace PacmanManager.RepoHost.Services;

/// <summary>
/// The <see cref="IJobScheduler"/> that commits the job and the message through Wolverine's EF Core
/// transactional outbox.
/// </summary>
/// <remarks>
/// The job is added to the outbox's <see cref="PacmanManagerDbContext"/> and the message published
/// through the outbox, so one <c>SaveChangesAsync</c> writes both the job row and Wolverine's outgoing
/// envelope in the same transaction. The message is handed to RabbitMQ only after that commit; if the
/// hand-over itself fails, Wolverine's durable outbox sends the stored envelope later.
/// </remarks>
/// <param name="outbox">The outbox over the request's <see cref="PacmanManagerDbContext"/>.</param>
internal class OutboxJobScheduler(IDbContextOutbox<PacmanManagerDbContext> outbox) : IJobScheduler
{
    /// <inheritdoc />
    public async Task<Entities.Job> ScheduleAsync<TMessage>(
        TMessage message,
        Guid? userId,
        IReadOnlyCollection<AffectedEntity> affectedEntities,
        CancellationToken cancellationToken = default)
        where TMessage : notnull
    {
        ArgumentNullException.ThrowIfNull(affectedEntities);

        var job = Entities.Job.For(message, userId);
        foreach (var entity in affectedEntities)
        {
            job.AffectedEntities.Add(new JobAffectedEntity
            {
                JobId = job.Id,
                EntityType = entity.Type,
                EntityId = entity.Id,
            });
        }

        outbox.DbContext.Jobs.Add(job);

        // The Worker's job-tracking handler finds the job by this header, and runs the message the
        // job stores rather than the copy on the wire.
        await outbox.PublishAsync(message,
            new DeliveryOptions().WithHeader(JobEnvelopeHeaders.JobId, job.Id.ToString()));

        await outbox.SaveChangesAndFlushMessagesAsync(cancellationToken);
        return job;
    }
}
