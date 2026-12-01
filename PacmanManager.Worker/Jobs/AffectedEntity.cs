using PacmanManager.Entities;

namespace PacmanManager.Worker.Jobs;

/// <summary>
/// An entity a job's handler affected, which <see cref="JobTrackingHandler{TMessage}"/> records on the
/// job as a <see cref="JobAffectedEntity"/> when the job completes.
/// </summary>
/// <param name="EntityType">The kind of entity.</param>
/// <param name="EntityId">The entity's id.</param>
public record AffectedEntity(JobEntityType EntityType, Guid EntityId);
