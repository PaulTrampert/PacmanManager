namespace PacmanManager.Worker.Jobs;

/// <summary>
/// Thrown by a job's handler to report a deliberate rejection: a decision about the message that
/// running it again cannot change, such as a repository that no longer exists. The job is marked
/// <see cref="PacmanManager.Entities.JobState.Failed"/> at once, with this exception's message as its
/// error, and the message is never retried.
/// </summary>
/// <remarks>
/// Any other exception is a failure that a retry may get past; see <see cref="JobRetryPolicy"/>.
/// </remarks>
public class JobRejectedException : Exception
{
    /// <summary>
    /// A rejection for the reason <paramref name="message"/> gives, which becomes the job's error.
    /// </summary>
    /// <param name="message">Why the job is rejected.</param>
    public JobRejectedException(string message) : base(message)
    {
    }

    /// <summary>
    /// A rejection for the reason <paramref name="message"/> gives, caused by
    /// <paramref name="innerException"/>.
    /// </summary>
    /// <param name="message">Why the job is rejected.</param>
    /// <param name="innerException">The exception that led to the rejection.</param>
    public JobRejectedException(string message, Exception innerException) : base(message, innerException)
    {
    }
}
