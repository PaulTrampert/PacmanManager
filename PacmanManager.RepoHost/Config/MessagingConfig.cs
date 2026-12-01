namespace PacmanManager.RepoHost.Config;

/// <summary>
/// Where RepoHost sends the commands the Worker runs.
/// </summary>
public class MessagingConfig
{
    /// <summary>
    /// The configuration section this is bound from.
    /// </summary>
    public const string Section = "Messaging";

    /// <summary>
    /// The queue commands are sent to when configuration names no other: the one the Worker listens on
    /// by default.
    /// </summary>
    public const string DefaultWorkerQueueName = "pacmanmanager.worker";

    /// <summary>
    /// The RabbitMQ queue the Worker listens on, which every command RepoHost publishes is sent to.
    /// Wolverine declares it at startup if it does not exist.
    /// </summary>
    public string WorkerQueueName { get; set; } = DefaultWorkerQueueName;
}
