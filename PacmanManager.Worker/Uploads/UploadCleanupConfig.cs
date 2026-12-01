namespace PacmanManager.Worker.Uploads;

/// <summary>
/// How often the Worker sweeps the upload directory, and how old an upload must be before the sweep
/// may delete it.
/// </summary>
public class UploadCleanupConfig
{
    /// <summary>
    /// The configuration section this is bound from.
    /// </summary>
    public const string Section = "UploadCleanup";

    /// <summary>
    /// The time between one sweep and the next. The first sweep runs one interval after the Worker
    /// starts. Must be positive.
    /// </summary>
    public TimeSpan Interval { get; set; } = TimeSpan.FromHours(1);

    /// <summary>
    /// How long ago an upload must have last been written for a sweep to delete it. It keeps the sweep
    /// away from an upload whose job is still being committed. Must not be negative.
    /// </summary>
    public TimeSpan MinimumAge { get; set; } = TimeSpan.FromHours(1);
}
