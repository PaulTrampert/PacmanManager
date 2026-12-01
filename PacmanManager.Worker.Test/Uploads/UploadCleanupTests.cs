using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using PacmanManager.Commands;
using PacmanManager.Entities;
using PacmanManager.Packages.Infrastructure;
using PacmanManager.Worker.Uploads;

namespace PacmanManager.Worker.Test.Uploads;

/// <summary>
/// Covers which uploads a sweep deletes: only those old enough that no live publish job will read.
/// </summary>
[TestFixture]
public class UploadCleanupTests
{
    private const string UploadDirectory = "/data/tmp/package-uploads";

    private static readonly DateTimeOffset Now = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan MinimumAge = TimeSpan.FromHours(1);
    private static readonly DateTimeOffset Old = Now - MinimumAge - TimeSpan.FromMinutes(1);
    private static readonly DateTimeOffset Young = Now - MinimumAge + TimeSpan.FromMinutes(1);

    private PacmanManagerDbContext _dbContext = null!;
    private Mock<IFileSystem> _fileSystem = null!;
    private Dictionary<string, DateTimeOffset> _files = null!;
    private UploadCleanup _subject = null!;

    [SetUp]
    public void SetUp()
    {
        _dbContext = new PacmanManagerDbContext(new DbContextOptionsBuilder<PacmanManagerDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options);

        _files = new Dictionary<string, DateTimeOffset>();
        _fileSystem = new Mock<IFileSystem>();
        _fileSystem.Setup(f => f.DirectoryExists(UploadDirectory)).Returns(true);
        _fileSystem.Setup(f => f.EnumerateFiles(UploadDirectory)).Returns(() => _files.Keys.ToList());
        _fileSystem.Setup(f => f.GetLastWriteTimeUtc(It.IsAny<string>())).Returns((string p) => _files[p]);

        _subject = CreateSubject(NullLogger<UploadCleanup>.Instance);
    }

    private UploadCleanup CreateSubject(ILogger<UploadCleanup> logger)
    {
        var pathResolver = new Mock<IPackagePathResolver>();
        pathResolver.Setup(r => r.GetUploadDirectory()).Returns(UploadDirectory);

        return new UploadCleanup(
            _dbContext,
            _fileSystem.Object,
            pathResolver.Object,
            new FixedTimeProvider(Now),
            Options.Create(new UploadCleanupConfig { MinimumAge = MinimumAge }),
            logger);
    }

    [TearDown]
    public void TearDown() => _dbContext.Dispose();

    private string AddUpload(string name, DateTimeOffset lastWritten)
    {
        var path = $"{UploadDirectory}/{name}";
        _files[path] = lastWritten;
        return path;
    }

    private async Task AddPublishJobAsync(string packageFilePath, JobState state)
    {
        var job = Job.For(new PublishPackageCommand { RepositoryId = Guid.CreateVersion7(), PackageFilePath = packageFilePath },
            userId: null);
        job.State = state;
        _dbContext.Jobs.Add(job);
        await _dbContext.SaveChangesAsync();
    }

    [TestCase(JobState.Pending)]
    [TestCase(JobState.Running)]
    public async Task RunAsync_KeepsAnOldFileThatALiveJobWillPublish(JobState state)
    {
        var path = AddUpload("live.upload", Old);
        await AddPublishJobAsync(path, state);

        var deleted = await _subject.RunAsync(CancellationToken.None);

        Assert.That(deleted, Is.Zero);
        _fileSystem.Verify(f => f.Delete(It.IsAny<string>()), Times.Never);
    }

    [Test]
    public async Task RunAsync_KeepsAFileYoungerThanTheMinimumAge()
    {
        AddUpload("young.upload", Young);

        var deleted = await _subject.RunAsync(CancellationToken.None);

        Assert.That(deleted, Is.Zero);
        _fileSystem.Verify(f => f.Delete(It.IsAny<string>()), Times.Never);
    }

    [TestCase(JobState.Completed)]
    [TestCase(JobState.Failed)]
    public async Task RunAsync_DeletesAnOldFileWhoseOnlyJobIsFinal(JobState state)
    {
        var path = AddUpload("finished.upload", Old);
        await AddPublishJobAsync(path, state);

        var deleted = await _subject.RunAsync(CancellationToken.None);

        Assert.That(deleted, Is.EqualTo(1));
        _fileSystem.Verify(f => f.Delete(path), Times.Once);
    }

    [Test]
    public async Task RunAsync_DeletesAnOldFileWithNoJob()
    {
        var path = AddUpload("orphan.upload", Old);

        var deleted = await _subject.RunAsync(CancellationToken.None);

        Assert.That(deleted, Is.EqualTo(1));
        _fileSystem.Verify(f => f.Delete(path), Times.Once);
    }

    [Test]
    public async Task RunAsync_IgnoresLiveJobsOfOtherMessageTypes()
    {
        // Only a publish job's message names an upload; another kind of job holding the same JSON
        // shape keeps nothing alive.
        var path = AddUpload("orphan.upload", Old);
        _dbContext.Jobs.Add(new Job
        {
            MessageType = "PacmanManager.Commands.SomeOtherCommand",
            Message = $$"""{"packageFilePath":"{{path}}"}""",
        });
        await _dbContext.SaveChangesAsync();

        var deleted = await _subject.RunAsync(CancellationToken.None);

        Assert.That(deleted, Is.EqualTo(1));
        _fileSystem.Verify(f => f.Delete(path), Times.Once);
    }

    [Test]
    public async Task RunAsync_SortsEachFileOnItsOwnMerits()
    {
        var live = AddUpload("live.upload", Old);
        await AddPublishJobAsync(live, JobState.Pending);
        AddUpload("young.upload", Young);
        var orphan = AddUpload("orphan.upload", Old);

        var deleted = await _subject.RunAsync(CancellationToken.None);

        Assert.That(deleted, Is.EqualTo(1));
        _fileSystem.Verify(f => f.Delete(orphan), Times.Once);
        _fileSystem.Verify(f => f.Delete(It.IsNotIn(orphan)), Times.Never);
    }

    [Test]
    public async Task RunAsync_LogsAFileThatFailsToDeleteAndCarriesOn()
    {
        var stuck = AddUpload("a-stuck.upload", Old);
        var orphan = AddUpload("b-orphan.upload", Old);
        _fileSystem.Setup(f => f.Delete(stuck)).Throws(new IOException("Device or resource busy"));
        var logger = new Mock<ILogger<UploadCleanup>>();
        var subject = CreateSubject(logger.Object);

        var deleted = await subject.RunAsync(CancellationToken.None);

        Assert.That(deleted, Is.EqualTo(1));
        _fileSystem.Verify(f => f.Delete(orphan), Times.Once);
        logger.Verify(l => l.Log(
            LogLevel.Warning,
            It.IsAny<EventId>(),
            It.Is<It.IsAnyType>((v, _) => $"{v}".Contains(stuck)),
            It.IsAny<IOException>(),
            It.IsAny<Func<It.IsAnyType, Exception?, string>>()), Times.Once);
    }

    [Test]
    public async Task RunAsync_SkipsAFileThatDisappearsBeforeItIsDated()
    {
        var gone = AddUpload("gone.upload", Old);
        var orphan = AddUpload("orphan.upload", Old);
        _fileSystem.Setup(f => f.GetLastWriteTimeUtc(gone)).Throws(new FileNotFoundException("gone", gone));

        var deleted = await _subject.RunAsync(CancellationToken.None);

        Assert.That(deleted, Is.EqualTo(1));
        _fileSystem.Verify(f => f.Delete(orphan), Times.Once);
        _fileSystem.Verify(f => f.Delete(gone), Times.Never);
    }

    [Test]
    public async Task RunAsync_WhenTheUploadDirectoryDoesNotExist_DoesNothing()
    {
        _fileSystem.Setup(f => f.DirectoryExists(UploadDirectory)).Returns(false);

        var deleted = await _subject.RunAsync(CancellationToken.None);

        Assert.That(deleted, Is.Zero);
        _fileSystem.Verify(f => f.EnumerateFiles(It.IsAny<string>()), Times.Never);
        _fileSystem.Verify(f => f.CreateDirectory(It.IsAny<string>()), Times.Never);
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
