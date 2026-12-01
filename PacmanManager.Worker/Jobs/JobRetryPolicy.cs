using Wolverine;
using Wolverine.ErrorHandling;

namespace PacmanManager.Worker.Jobs;

/// <summary>
/// How often, and after what delays, Wolverine retries a job's message, declared once so that
/// Wolverine's error policy and <see cref="JobTrackingHandler{TMessage}"/>'s choice between
/// <see cref="PacmanManager.Entities.JobState.Pending"/> and <see cref="PacmanManager.Entities.JobState.Failed"/>
/// cannot disagree.
/// </summary>
public static class JobRetryPolicy
{
    /// <summary>
    /// The delay before each retry, growing from one retry to the next. There is one retry per delay.
    /// </summary>
    public static IReadOnlyList<TimeSpan> Delays { get; } =
    [
        TimeSpan.FromSeconds(1),
        TimeSpan.FromSeconds(5),
        TimeSpan.FromSeconds(15),
        TimeSpan.FromSeconds(30),
        TimeSpan.FromSeconds(60),
    ];

    /// <summary>
    /// How many times a failed message is retried after its first attempt.
    /// </summary>
    public static int MaxRetries => Delays.Count;

    /// <summary>
    /// Whether Wolverine will retry a message whose attempt numbered <paramref name="attempt"/> failed
    /// with an exception other than <see cref="JobRejectedException"/>.
    /// </summary>
    /// <param name="attempt">The failed attempt's number, as <see cref="Envelope.Attempts"/> gives it: 1 for the first.</param>
    /// <returns><c>true</c> while a retry remains.</returns>
    public static bool HasRetryRemaining(int attempt) => attempt <= MaxRetries;

    /// <summary>
    /// Adds the jobs' error policies to <paramref name="options"/>: a <see cref="JobRejectedException"/>
    /// is never retried and goes straight to the error queue, and any other exception is retried
    /// <see cref="MaxRetries"/> times after the <see cref="Delays"/>, then goes to the error queue.
    /// </summary>
    /// <param name="options">The Wolverine options being configured.</param>
    /// <returns>The same options.</returns>
    public static WolverineOptions AddJobErrorPolicies(this WolverineOptions options) =>
        options.AddJobErrorPolicies(Delays);

    /// <summary>
    /// The policies <see cref="AddJobErrorPolicies(WolverineOptions)"/> adds, with other delays, so that a
    /// test can exhaust the retries without waiting for them. There must be one delay per retry.
    /// </summary>
    /// <param name="options">The Wolverine options being configured.</param>
    /// <param name="delays">The delay before each retry; exactly <see cref="MaxRetries"/> of them.</param>
    /// <returns>The same options.</returns>
    /// <exception cref="ArgumentException"><paramref name="delays"/> is not <see cref="MaxRetries"/> long.</exception>
    internal static WolverineOptions AddJobErrorPolicies(this WolverineOptions options, IReadOnlyList<TimeSpan> delays)
    {
        if (delays.Count != MaxRetries)
        {
            throw new ArgumentException($"Expected {MaxRetries} delays, one per retry, not {delays.Count}.",
                nameof(delays));
        }

        options.OnException<JobRejectedException>().MoveToErrorQueue();
        options.OnException(e => e is not JobRejectedException).RetryWithCooldown(delays.ToArray());
        return options;
    }
}
