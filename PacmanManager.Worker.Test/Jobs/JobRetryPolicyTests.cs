using PacmanManager.Worker.Jobs;
using Wolverine;

namespace PacmanManager.Worker.Test.Jobs;

public class JobRetryPolicyTests
{
    [Test]
    public void MaxRetries_IsFiveWithAGrowingDelayBeforeEach()
    {
        Assert.That(JobRetryPolicy.MaxRetries, Is.EqualTo(5));
        Assert.That(JobRetryPolicy.Delays, Is.Ordered.Ascending.And.Unique);
        Assert.That(JobRetryPolicy.Delays, Has.All.GreaterThan(TimeSpan.Zero));
    }

    [TestCase(1, true)]
    [TestCase(5, true)]
    [TestCase(6, false)]
    [TestCase(7, false)]
    public void HasRetryRemaining_UntilTheAttemptAfterTheLastRetry(int attempt, bool expected)
    {
        Assert.That(JobRetryPolicy.HasRetryRemaining(attempt), Is.EqualTo(expected));
    }

    [Test]
    public void AddJobErrorPolicies_WithADelayCountOtherThanMaxRetries_Throws()
    {
        var options = new WolverineOptions();

        Assert.Throws<ArgumentException>(() => options.AddJobErrorPolicies([TimeSpan.Zero]));
    }
}
