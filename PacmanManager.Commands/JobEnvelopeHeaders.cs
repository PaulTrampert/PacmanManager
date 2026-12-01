namespace PacmanManager.Commands;

/// <summary>
/// Names of the message envelope headers that tie a command to the job that runs it. The command
/// itself stays a plain data object, so the job travels beside it, in the envelope.
/// </summary>
public static class JobEnvelopeHeaders
{
    /// <summary>
    /// The header holding the id of the job a command belongs to, as a <see cref="Guid"/> string. The
    /// publisher sets it when it sends the command; the Worker's job-tracking handler reads it to load
    /// the job.
    /// </summary>
    public const string JobId = "pacmanmanager-job-id";
}
