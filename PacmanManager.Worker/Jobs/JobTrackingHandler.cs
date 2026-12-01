using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using PacmanManager.Commands;
using PacmanManager.Entities;
using Wolverine;

namespace PacmanManager.Worker.Jobs;

/// <summary>
/// Runs a job's message and keeps the <see cref="Job"/> that tracks it up to date. Each command type
/// gets a small closed subclass, which Wolverine discovers as an ordinary handler of
/// <typeparamref name="TMessage"/>, and which supplies the work itself in <see cref="RunAsync"/>.
/// </summary>
/// <remarks>
/// <para>
/// The command travels as the message, and the id of its job in the
/// <see cref="JobEnvelopeHeaders.JobId"/> envelope header. The job's stored message is the one run:
/// the copy that arrived on the wire only routes the envelope here.
/// </para>
/// <para>
/// The job is <see cref="JobState.Running"/> while <see cref="RunAsync"/> runs, then
/// <see cref="JobState.Completed"/> with the entities it returned added; <see cref="JobState.Failed"/>
/// at once when it throws <see cref="JobRejectedException"/>; and, when it throws anything else,
/// <see cref="JobState.Pending"/> while <see cref="JobRetryPolicy"/> leaves a retry, or
/// <see cref="JobState.Failed"/> once none remains. The exception is rethrown either way, for
/// Wolverine's error policy to retry or dead-letter the message.
/// </para>
/// <para>
/// A message with no job id, or naming no job, is a rejection the job cannot record: it is logged and
/// <see cref="JobRejectedException"/> is thrown, so the message goes to the error queue unretried.
/// </para>
/// </remarks>
/// <param name="dbContext">The context the job is loaded and saved through.</param>
/// <param name="logger">Where the handler logs.</param>
/// <typeparam name="TMessage">The command type the job holds.</typeparam>
public abstract class JobTrackingHandler<TMessage>(PacmanManagerDbContext dbContext, ILogger logger)
{
    /// <summary>
    /// The context the job is loaded and saved through, for <see cref="RunAsync"/> to use too.
    /// Whatever <see cref="RunAsync"/> leaves unsaved is saved with the completed job.
    /// </summary>
    protected PacmanManagerDbContext DbContext { get; } = dbContext;

    /// <summary>
    /// Handles one delivery of <paramref name="message"/>: loads its job, runs it, and records the
    /// outcome on the job.
    /// </summary>
    /// <param name="message">The command as it arrived. Not run; the job's stored message is.</param>
    /// <param name="envelope">The envelope it arrived in, carrying the job id and the attempt number.</param>
    /// <param name="cancellationToken">Cancels the handling.</param>
    /// <exception cref="JobRejectedException">
    /// The job was rejected, or the message names no job; it is not retried.
    /// </exception>
    public async Task HandleAsync(TMessage message, Envelope envelope, CancellationToken cancellationToken)
    {
        var job = await LoadJobAsync(envelope, cancellationToken);
        if (job.State is JobState.Completed or JobState.Failed)
        {
            logger.LogWarning("Job {JobId} is already {State}; its message is not run again.", job.Id, job.State);
            return;
        }

        Job<TMessage> view;
        try
        {
            view = job.As<TMessage>();
        }
        catch (JobMessageTypeException ex)
        {
            await RecordAsync(job.Id, JobState.Failed, ex.Message);
            throw new JobRejectedException(ex.Message, ex);
        }

        job.State = JobState.Running;
        job.Error = null;
        await DbContext.SaveChangesAsync(cancellationToken);

        IEnumerable<AffectedEntity> affected;
        try
        {
            affected = await RunAsync(view, cancellationToken);
        }
        catch (JobRejectedException ex)
        {
            logger.LogWarning(ex, "Job {JobId} was rejected.", job.Id);
            await RecordAsync(job.Id, JobState.Failed, ex.Message);
            throw;
        }
        catch (Exception ex)
        {
            if (JobRetryPolicy.HasRetryRemaining(envelope.Attempts))
            {
                logger.LogWarning(ex, "Job {JobId} failed on attempt {Attempt}; it will be retried.",
                    job.Id, envelope.Attempts);
                await RecordAsync(job.Id, JobState.Pending, null);
            }
            else
            {
                logger.LogError(ex, "Job {JobId} failed on attempt {Attempt}, its last.", job.Id, envelope.Attempts);
                await RecordAsync(job.Id, JobState.Failed, ex.Message);
            }

            throw;
        }

        foreach (var entity in affected.Distinct())
        {
            if (!job.AffectedEntities.Any(e => e.EntityType == entity.EntityType && e.EntityId == entity.EntityId))
            {
                job.AffectedEntities.Add(new JobAffectedEntity
                {
                    JobId = job.Id,
                    EntityType = entity.EntityType,
                    EntityId = entity.EntityId,
                });
            }
        }

        job.State = JobState.Completed;
        await DbContext.SaveChangesAsync(cancellationToken);
    }

    /// <summary>
    /// Does the job's work.
    /// </summary>
    /// <param name="job">
    /// The job's typed view: its message, and the user the work runs as.
    /// </param>
    /// <param name="cancellationToken">Cancels the work.</param>
    /// <returns>
    /// The entities the work affected that the job did not already record, which may be none.
    /// </returns>
    /// <exception cref="JobRejectedException">
    /// The work is rejected: running it again would reach the same decision.
    /// </exception>
    protected abstract Task<IEnumerable<AffectedEntity>> RunAsync(Job<TMessage> job, CancellationToken cancellationToken);

    private async Task<Job> LoadJobAsync(Envelope envelope, CancellationToken cancellationToken)
    {
        var header = envelope.Headers.TryGetValue(JobEnvelopeHeaders.JobId, out var value) ? value : null;
        if (!Guid.TryParse(header, out var jobId))
        {
            logger.LogError("Message {EnvelopeId} of type {MessageType} has no valid {Header} header: {Value}.",
                envelope.Id, typeof(TMessage).FullName, JobEnvelopeHeaders.JobId, header);
            throw new JobRejectedException($"The message has no valid {JobEnvelopeHeaders.JobId} header.");
        }

        var job = await DbContext.Jobs
            .Include(j => j.User)
            .Include(j => j.AffectedEntities)
            .SingleOrDefaultAsync(j => j.Id == jobId, cancellationToken);
        if (job is null)
        {
            logger.LogError("Message {EnvelopeId} of type {MessageType} names job {JobId}, which does not exist.",
                envelope.Id, typeof(TMessage).FullName, jobId);
            throw new JobRejectedException($"Job {jobId} does not exist.");
        }

        return job;
    }

    /// <summary>
    /// Records a failed attempt's outcome on the job, discarding whatever the attempt left unsaved, so
    /// that only the job's state is written. It is saved even when the handling was cancelled.
    /// </summary>
    private async Task RecordAsync(Guid jobId, JobState state, string? error)
    {
        DbContext.ChangeTracker.Clear();
        var job = await DbContext.Jobs.SingleAsync(j => j.Id == jobId, CancellationToken.None);
        job.State = state;
        job.Error = error;
        await DbContext.SaveChangesAsync(CancellationToken.None);
    }
}
