using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using PacmanManager.Worker.Uploads;

namespace PacmanManager.Worker.Test.Uploads;

/// <summary>
/// Covers how the scheduled service runs each sweep: in a scope of its own, and without letting a
/// failed sweep stop the Worker.
/// </summary>
[TestFixture]
public class UploadCleanupServiceTests
{
    private Mock<IUploadCleanup> _cleanup = null!;
    private ServiceProvider _services = null!;
    private UploadCleanupService _subject = null!;

    [SetUp]
    public void SetUp()
    {
        _cleanup = new Mock<IUploadCleanup>();
        _services = new ServiceCollection()
            .AddScoped(_ => _cleanup.Object)
            .BuildServiceProvider();

        _subject = new UploadCleanupService(
            _services.GetRequiredService<IServiceScopeFactory>(),
            TimeProvider.System,
            Options.Create(new UploadCleanupConfig()),
            NullLogger<UploadCleanupService>.Instance);
    }

    [TearDown]
    public async Task TearDown()
    {
        _subject.Dispose();
        await _services.DisposeAsync();
    }

    [Test]
    public async Task RunOnceAsync_RunsASweep()
    {
        await _subject.RunOnceAsync(CancellationToken.None);

        _cleanup.Verify(c => c.RunAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Test]
    public async Task RunOnceAsync_WhenTheSweepFails_DoesNotThrow()
    {
        _cleanup.Setup(c => c.RunAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("The database is unreachable."));

        await Assert.DoesNotThrowAsync(() => _subject.RunOnceAsync(CancellationToken.None));
    }

    [Test]
    public async Task RunOnceAsync_WhenStopping_LetsTheCancellationThrough()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        _cleanup.Setup(c => c.RunAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException(cancellation.Token));

        await Assert.CatchAsync<OperationCanceledException>(() => _subject.RunOnceAsync(cancellation.Token));
    }
}
