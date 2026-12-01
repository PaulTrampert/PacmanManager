using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using PacmanManager.Worker.Uploads;

namespace PacmanManager.Worker.Test.Uploads;

/// <summary>
/// Covers how the scheduled service runs each sweep: only while it holds the replicas' lock, in a
/// scope of its own, and without letting a failed sweep stop the Worker.
/// </summary>
[TestFixture]
public class UploadCleanupServiceTests
{
    private Mock<IUploadCleanup> _cleanup = null!;
    private Mock<IUploadCleanupLock> _lock = null!;
    private Mock<IAsyncDisposable> _held = null!;
    private ServiceProvider _services = null!;
    private UploadCleanupService _subject = null!;

    [SetUp]
    public void SetUp()
    {
        _cleanup = new Mock<IUploadCleanup>();
        _held = new Mock<IAsyncDisposable>();
        _lock = new Mock<IUploadCleanupLock>();
        _lock.Setup(l => l.TryAcquireAsync(It.IsAny<CancellationToken>())).ReturnsAsync(_held.Object);
        _services = new ServiceCollection()
            .AddScoped(_ => _cleanup.Object)
            .BuildServiceProvider();

        _subject = new UploadCleanupService(
            _services.GetRequiredService<IServiceScopeFactory>(),
            _lock.Object,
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
    public async Task RunOnceAsync_HoldsTheLockForTheWholeSweep()
    {
        var releasedDuringSweep = true;
        _cleanup.Setup(c => c.RunAsync(It.IsAny<CancellationToken>()))
            .Callback(() => releasedDuringSweep = _held.Invocations.Count > 0)
            .ReturnsAsync(0);

        await _subject.RunOnceAsync(CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(releasedDuringSweep, Is.False);
            _held.Verify(h => h.DisposeAsync(), Times.Once);
        });
    }

    [Test]
    public async Task RunOnceAsync_WhenAnotherReplicaHoldsTheLock_SkipsTheSweep()
    {
        _lock.Setup(l => l.TryAcquireAsync(It.IsAny<CancellationToken>())).ReturnsAsync((IAsyncDisposable?)null);

        await _subject.RunOnceAsync(CancellationToken.None);

        _cleanup.Verify(c => c.RunAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Test]
    public async Task RunOnceAsync_WhenTheSweepFails_ReleasesTheLock()
    {
        _cleanup.Setup(c => c.RunAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("The database is unreachable."));

        await _subject.RunOnceAsync(CancellationToken.None);

        _held.Verify(h => h.DisposeAsync(), Times.Once);
    }

    [Test]
    public async Task RunOnceAsync_WhenTheLockCannotBeTried_DoesNotThrow()
    {
        _lock.Setup(l => l.TryAcquireAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("The database is unreachable."));

        await Assert.DoesNotThrowAsync(() => _subject.RunOnceAsync(CancellationToken.None));
        _cleanup.Verify(c => c.RunAsync(It.IsAny<CancellationToken>()), Times.Never);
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
