using Microsoft.Extensions.Logging;
using PacmanManager.Entities;
using PacmanManager.Worker.Jobs;

namespace PacmanManager.Worker.Test.Jobs;

/// <summary>A command for the test handler.</summary>
public record TestCommand(string Value);

/// <summary>A command no handler in the tests runs, to give a job the wrong message type.</summary>
public record OtherCommand(string Value);

/// <summary>What <see cref="TestCommandJobHandler"/> does when run, and what it was run with.</summary>
public class TestJobBehaviour
{
    public Func<Job<TestCommand>, Task<IEnumerable<AffectedEntity>>> Run { get; set; } =
        _ => Task.FromResult(Enumerable.Empty<AffectedEntity>());

    public List<Job<TestCommand>> Runs { get; } = [];
}

/// <summary>A closed job-tracking handler, as each command gets one, discovered by Wolverine.</summary>
public class TestCommandJobHandler(
    PacmanManagerDbContext dbContext,
    ILogger<TestCommandJobHandler> logger,
    TestJobBehaviour behaviour)
    : JobTrackingHandler<TestCommand>(dbContext, logger)
{
    protected override Task<IEnumerable<AffectedEntity>> RunAsync(Job<TestCommand> job,
        CancellationToken cancellationToken)
    {
        lock (behaviour.Runs)
        {
            behaviour.Runs.Add(job);
        }

        return behaviour.Run(job);
    }
}
