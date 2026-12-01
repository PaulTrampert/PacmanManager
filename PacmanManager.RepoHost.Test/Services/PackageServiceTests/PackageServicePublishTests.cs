using PacmanManager.Authentication;
using LibAlpmSharp;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Moq;
using PacmanManager.CliTools;
using PacmanManager.Commands;
using PacmanManager.Entities;
using PacmanManager.RepoHost.Exceptions;
using PacmanManager.RepoHost.Models;
using PacmanManager.RepoHost.Services;
using PacmanManager.TestUtils;
using PacmanManager.Packages;
using PacmanManager.Packages.Infrastructure;
using PacmanManager.Packages.Exceptions;
using PacmanManager.Packages.LibAlpm;
using PacmanManager.Packages.Authorization;
using JobModel = PacmanManager.RepoHost.Models.Job;

namespace PacmanManager.RepoHost.Test.Services.PackageServiceTests;

/// <summary>
/// Tests for <c>PackageService</c>'s publish path: authorizing the change, receiving the upload,
/// validating it and scheduling the job that publishes it. What publishing then does is
/// <c>PackagePublisherPublishTests</c>' subject, in <c>PacmanManager.Packages.Test</c>, and how the
/// job and its message are committed is <c>OutboxJobSchedulerTests</c>'.
/// </summary>
/// <remarks>
/// <para>
/// The file system, the path resolver and the publisher are the real ones over a temporary
/// <c>DATA_DIR</c>, so that what is left in the upload directory is what is actually on disk, and
/// the validation is the one the Worker applies. libalpm and the CLI tools are doubles, since the
/// point of each test is what the service does with what they report, and so is the job scheduler,
/// which records what it was asked to schedule.
/// </para>
/// <para>
/// The uploaded bytes are the committed fixture package, so the compression sniffing that names the
/// stored file is exercised for real.
/// </para>
/// </remarks>
[TestFixture]
public class PackageServicePublishTests
{
    private string _dataDir = null!;
    private PacmanManagerDbContext _dbContext = null!;
    private TestActorAccessor _actors = null!;
    private Mock<ICliToolRunner> _cliRunner = null!;
    private Mock<ILibAlpm> _libAlpm = null!;
    private Mock<IJobScheduler> _jobScheduler = null!;
    private PackagePathResolver _pathResolver = null!;
    private PackagePublisher _publisher = null!;
    private PackageService _service = null!;

    /// <summary>What the scheduler was asked to schedule, in order.</summary>
    private List<ScheduledJob> _scheduled = null!;

    private User _owner = null!;
    private User _other = null!;
    private PacmanRepository _repository = null!;
    private PacmanRepository _othersPublicRepository = null!;
    private PacmanRepository _othersPrivateRepository = null!;

    private byte[] _fixtureBytes = null!;

    private string _packageName = PackageFixtures.MinimalPackageName;
    private string _packageVersion = PackageFixtures.MinimalPackageVersion;
    private string _packageArchitecture = PackageFixtures.MinimalPackageArchitecture;

    [SetUp]
    public void SetUp()
    {
        _dataDir = Path.Combine(Path.GetTempPath(), $"pacmanmanager-publish-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dataDir);

        var options = new DbContextOptionsBuilder<PacmanManagerDbContext>()
            .UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString())
            .Options;
        _dbContext = new PacmanManagerDbContext(options);

        _owner = _dbContext.Add(new User { DisplayName = "owner", NormalizedDisplayName = "owner", Email = "owner@test.com" }).Entity;
        _other = _dbContext.Add(new User { DisplayName = "somebody else", NormalizedDisplayName = "somebody else", Email = "other@test.com" }).Entity;
        _dbContext.SaveChanges();

        _repository = GivenRepository("mine", _owner, isPublic: false);
        _othersPublicRepository = GivenRepository("theirs-public", _other, isPublic: true);
        _othersPrivateRepository = GivenRepository("theirs-private", _other, isPublic: false);
        _dbContext.SaveChanges();

        _fixtureBytes = File.ReadAllBytes(PackageFixtures.MinimalPackagePath);

        _packageName = PackageFixtures.MinimalPackageName;
        _packageVersion = PackageFixtures.MinimalPackageVersion;
        _packageArchitecture = PackageFixtures.MinimalPackageArchitecture;

        _cliRunner = new Mock<ICliToolRunner>();
        _cliRunner
            .Setup(c => c.RunToolAsync(It.IsAny<ICliTool>(), It.IsAny<ICliOutputHandler>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(0);

        _libAlpm = new Mock<ILibAlpm>();
        _libAlpm
            .Setup(a => a.LoadPackageFile(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<int>()))
            .Returns(() => LoadedPackage());

        var settings = Options.Create(new PacmanConfigSettings { DataDir = _dataDir });
        _pathResolver = new PackagePathResolver(settings);

        _scheduled = [];
        _jobScheduler = new Mock<IJobScheduler>();
        _jobScheduler
            .Setup(s => s.ScheduleAsync(It.IsAny<PublishPackageCommand>(), It.IsAny<Guid?>(),
                It.IsAny<IReadOnlyCollection<AffectedEntity>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((PublishPackageCommand command, Guid? userId, IReadOnlyCollection<AffectedEntity> affected,
                CancellationToken _) =>
            {
                var job = PacmanManager.Entities.Job.For(command, userId);
                foreach (var entity in affected)
                {
                    job.AffectedEntities.Add(new JobAffectedEntity
                        { JobId = job.Id, EntityType = entity.Type, EntityId = entity.Id });
                }

                _scheduled.Add(new ScheduledJob(command, userId, affected.ToList(),
                    File.Exists(command.PackageFilePath) ? File.ReadAllBytes(command.PackageFilePath) : null));
                return job;
            });

        _actors = new TestActorAccessor { Actor = Actor.For(_owner, ActorScope.Unrestricted) };
        // The publisher is the real one, so that what the request refuses is what the Worker would.
        // PackagePublisherPublishTests covers the rules themselves.
        _publisher = new PackagePublisher(
            _dbContext,
            _cliRunner.Object,
            new PhysicalFileSystem(),
            _pathResolver,
            Mock.Of<IRepositoryDatabaseLock>(MockBehavior.Strict),
            new PackageFileReader(new Lazy<ILibAlpm>(() => _libAlpm.Object)),
            new TestOutputLogger<PackagePublisher>());
        _service = new PackageService(
            _dbContext,
            _actors,
            new PackageAccessPolicy(new RepositoryAccessPolicy()),
            _publisher,
            _jobScheduler.Object,
            new PhysicalFileSystem(),
            _pathResolver,
            new TestOutputLogger<PackageService>());
    }

    [TearDown]
    public void TearDown()
    {
        _dbContext.Database.EnsureDeleted();
        _dbContext.Dispose();

        if (Directory.Exists(_dataDir))
        {
            Directory.Delete(_dataDir, recursive: true);
        }
    }

    #region Scheduling

    [Test]
    public async Task PublishPackageAsync_ReturnsAPendingJobNamingTheRepository()
    {
        // Act
        var job = await PublishAsync();

        // Assert
        Assert.Multiple(() =>
        {
            Assert.That(job, Is.Not.Null);
            Assert.That(job!.State, Is.EqualTo(JobState.Pending));
            Assert.That(job.AffectedEntities, Is.EqualTo(new[]
            {
                new AffectedEntity { Type = JobEntityType.Repository, Id = _repository.Id },
            }));
            Assert.That(job.Error, Is.Null);
        });
    }

    [Test]
    public async Task PublishPackageAsync_SchedulesAPublishOfTheUploadAsTheCurrentUser()
    {
        // Act
        await PublishAsync();

        // Assert
        Assert.That(_scheduled, Has.Count.EqualTo(1));
        var scheduled = _scheduled.Single();
        Assert.Multiple(() =>
        {
            Assert.That(scheduled.Command.RepositoryId, Is.EqualTo(_repository.Id));
            Assert.That(Path.GetDirectoryName(scheduled.Command.PackageFilePath),
                Is.EqualTo(_pathResolver.GetUploadDirectory()), "The upload is written to the upload directory.");
            Assert.That(scheduled.UploadBytes, Is.EqualTo(_fixtureBytes),
                "The upload is on disk, byte for byte, by the time the job is scheduled.");
            Assert.That(scheduled.UserId, Is.EqualTo(_owner.Id));
            Assert.That(scheduled.AffectedEntities, Is.EqualTo(new[]
            {
                new AffectedEntity { Type = JobEntityType.Repository, Id = _repository.Id },
            }));
        });
    }

    [Test]
    public async Task PublishPackageAsync_LeavesTheUploadInPlaceForTheWorker()
    {
        // Act
        await PublishAsync();

        // Assert
        var uploadPath = _scheduled.Single().Command.PackageFilePath;
        Assert.That(File.ReadAllBytes(uploadPath), Is.EqualTo(_fixtureBytes));
    }

    [Test]
    public async Task PublishPackageAsync_PublishesNothingItself()
    {
        // Act
        await PublishAsync();

        // Assert
        Assert.Multiple(() =>
        {
            Assert.That(_dbContext.PacmanPackages.Any(), Is.False, "The Worker stores the package, not the request.");
            Assert.That(Directory.Exists(_pathResolver.GetRepositoryDirectory(_repository.Id)), Is.False);
        });
        _cliRunner.VerifyNoOtherCalls();
    }

    [Test]
    public async Task PublishPackageAsync_GivesEachUploadAFileOfItsOwn()
    {
        // Arrange
        await PublishAsync();
        _packageVersion = PackageFixtures.UpgradePackageVersion;

        // Act
        await PublishAsync();

        // Assert
        Assert.That(_scheduled.Select(s => s.Command.PackageFilePath).Distinct().Count(), Is.EqualTo(2));
    }

    [Test]
    public async Task PublishPackageAsync_LeavesTheUpload_WhenSchedulingFails()
    {
        // Whether a failed schedule committed is not knowable here, so the upload stays for the
        // Worker, or for the upload cleanup if no live job names it.
        // Arrange
        _jobScheduler
            .Setup(s => s.ScheduleAsync(It.IsAny<PublishPackageCommand>(), It.IsAny<Guid?>(),
                It.IsAny<IReadOnlyCollection<AffectedEntity>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("The broker is down."));

        // Act & Assert
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await PublishAsync());
        Assert.That(UploadedFiles(), Has.Length.EqualTo(1));
    }

    #endregion

    #region Validation

    [Test]
    public async Task PublishPackageAsync_RejectsAFileLibAlpmCannotRead_BeforeAnyJobExists()
    {
        // Arrange
        _libAlpm
            .Setup(a => a.LoadPackageFile(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<int>()))
            .Throws(new AlpmException("not a package"));

        // Act & Assert
        await Assert.ThrowsAsync<UnreadablePackageException>(async () => await PublishAsync());
        AssertRefusedWithoutTrace();
    }

    [Test]
    public async Task PublishPackageAsync_RejectsAFileInNoSupportedCompressionFormat_BeforeAnyJobExists()
    {
        // Act & Assert
        await Assert.ThrowsAsync<UnsupportedPackageCompressionException>(
            async () => await PublishAsync("this is not a package"u8.ToArray()));
        AssertRefusedWithoutTrace();
    }

    [Test]
    public async Task PublishPackageAsync_RejectsAnArchitectureTheRepositoryDoesNotServe_BeforeAnyJobExists()
    {
        // Arrange
        _packageArchitecture = "aarch64";

        // Act & Assert
        await Assert.ThrowsAsync<PackageArchitectureMismatchException>(async () => await PublishAsync());
        AssertRefusedWithoutTrace();
    }

    [Test]
    public async Task PublishPackageAsync_RejectsAVersionThatIsNotNewer_BeforeAnyJobExists()
    {
        // Arrange
        await GivenPublishedAsync(_repository);

        // Act & Assert
        await Assert.ThrowsAsync<PackageNotNewerException>(async () => await PublishAsync());
        AssertRefusedWithoutTrace();
    }

    [Test]
    public async Task PublishPackageAsync_AcceptsANewerVersion()
    {
        // Arrange
        await GivenPublishedAsync(_repository);
        _packageVersion = PackageFixtures.UpgradePackageVersion;

        // Act
        var job = await PublishAsync();

        // Assert
        Assert.That(job, Is.Not.Null);
    }

    [Test]
    public async Task PublishPackageAsync_NeverComparesWithABuildForAnotherSpecificArchitecture()
    {
        // Arrange: a newer build for aarch64 is beside the x86_64 build being published, and neither
        // replaces the other, so the older x86_64 version is valid.
        var repository = GivenRepository("multi", _owner, isPublic: false, [Architectures.X86_64, "aarch64"]);
        _dbContext.SaveChanges();
        _packageArchitecture = "aarch64";
        _packageVersion = PackageFixtures.UpgradePackageVersion;
        await GivenPublishedAsync(repository);
        _packageArchitecture = Architectures.X86_64;
        _packageVersion = PackageFixtures.MinimalPackageVersion;

        // Act
        var job = await PublishAsync(repository.Id);

        // Assert
        Assert.That(job, Is.Not.Null);
    }

    [Test]
    public async Task PublishPackageAsync_DiscardsTheUpload_WhenTheBodyIsCutShort()
    {
        // Arrange
        var body = new FailingStream(_fixtureBytes, new IOException("The client went away."));

        // Act & Assert
        await Assert.ThrowsAsync<IOException>(async () => await _service.PublishPackageAsync(_repository.Id, body));
        AssertRefusedWithoutTrace();
    }

    #endregion

    #region Authorization

    [Test]
    public async Task PublishPackageAsync_ReturnsNull_ForSomebodyElsesPrivateRepository_WithoutReadingTheBody()
    {
        // Arrange
        using var body = new MemoryStream(_fixtureBytes);

        // Act
        var result = await _service.PublishPackageAsync(_othersPrivateRepository.Id, body);

        // Assert
        Assert.Multiple(() =>
        {
            Assert.That(result, Is.Null, "A private repository must be indistinguishable from one that is not there.");
            Assert.That(body.Position, Is.Zero, "Authorization comes before the body is read.");
        });
        AssertRefusedWithoutTrace();
    }

    [Test]
    public async Task PublishPackageAsync_Throws_ForSomebodyElsesPublicRepository_WithoutReadingTheBody()
    {
        // Arrange
        using var body = new MemoryStream(_fixtureBytes);

        // Act & Assert
        var thrown = await Assert.ThrowsAsync<PackageForbiddenException>(
            async () => await _service.PublishPackageAsync(_othersPublicRepository.Id, body));

        Assert.Multiple(() =>
        {
            Assert.That(thrown!.RepositoryId, Is.EqualTo(_othersPublicRepository.Id));
            Assert.That(body.Position, Is.Zero, "An unauthorized caller does not get to upload megabytes first.");
        });
        AssertRefusedWithoutTrace();
    }

    [Test]
    public async Task PublishPackageAsync_Throws_WhenThereIsNoCurrentUser()
    {
        // Arrange
        _actors.Actor = Actor.Anonymous;
        using var body = new MemoryStream(_fixtureBytes);

        // Act & Assert
        await Assert.ThrowsAsync<NoCurrentUserException>(
            async () => await _service.PublishPackageAsync(_othersPublicRepository.Id, body));
        Assert.That(body.Position, Is.Zero);
        AssertRefusedWithoutTrace();
    }

    [Test]
    public async Task PublishPackageAsync_ReturnsNull_WhenTheRepositoryDoesNotExist()
    {
        // Act
        var result = await PublishAsync(Guid.NewGuid());

        // Assert
        Assert.That(result, Is.Null);
        AssertRefusedWithoutTrace();
    }

    #endregion

    #region Helpers

    /// <summary>What one call to the job scheduler asked for.</summary>
    /// <param name="Command">The command scheduled.</param>
    /// <param name="UserId">The user the job is recorded against.</param>
    /// <param name="AffectedEntities">The entities the job was scheduled naming.</param>
    /// <param name="UploadBytes">What the upload held when the job was scheduled, or null if it was missing.</param>
    private sealed record ScheduledJob(
        PublishPackageCommand Command,
        Guid? UserId,
        List<AffectedEntity> AffectedEntities,
        byte[]? UploadBytes);

    /// <summary>
    /// A body that yields <paramref name="content"/> and then fails, as a connection dropped mid-upload
    /// does.
    /// </summary>
    private sealed class FailingStream(byte[] content, Exception failure) : MemoryStream(content)
    {
        public override int Read(Span<byte> buffer)
        {
            var read = base.Read(buffer);
            return read > 0 ? read : throw failure;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = base.Read(buffer.Span);
            return read > 0 ? ValueTask.FromResult(read) : ValueTask.FromException<int>(failure);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    /// <summary>
    /// Asserts that a refused publish left no upload behind and scheduled no job.
    /// </summary>
    private void AssertRefusedWithoutTrace()
    {
        Assert.Multiple(() =>
        {
            Assert.That(UploadedFiles(), Is.Empty, "No upload is left behind.");
            Assert.That(_scheduled, Is.Empty, "No job is created.");
        });
    }

    /// <summary>
    /// The files in the upload directory.
    /// </summary>
    private string[] UploadedFiles()
    {
        var directory = _pathResolver.GetUploadDirectory();
        return Directory.Exists(directory) ? Directory.GetFiles(directory) : [];
    }

    /// <summary>
    /// Stores the package libalpm currently reports in <paramref name="repository"/>, as a completed
    /// publish job would have, without going through the service.
    /// </summary>
    private async Task GivenPublishedAsync(PacmanRepository repository)
    {
        var uploadPath = Path.Combine(_dataDir, $"{Guid.NewGuid():N}.seed");
        await File.WriteAllBytesAsync(uploadPath, _fixtureBytes);
        await using var content = File.OpenRead(uploadPath);
        var upload = await PackageUpload.MeasureAsync(uploadPath, content);
        await new PackagePublisher(
                _dbContext,
                _cliRunner.Object,
                new PhysicalFileSystem(),
                _pathResolver,
                Mock.Of<IRepositoryDatabaseLock>(l =>
                    l.AcquireAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()) == Task.FromResult(Mock.Of<IDisposable>())),
                new PackageFileReader(new Lazy<ILibAlpm>(() => _libAlpm.Object)),
                new TestOutputLogger<PackagePublisher>())
            .PublishAsync(repository, _owner, upload);
        _cliRunner.Invocations.Clear();
    }

    private Task<JobModel?> PublishAsync(
        byte[]? content = null,
        CancellationToken cancellationToken = default) =>
        PublishAsync(_repository.Id, content, cancellationToken);

    private Task<JobModel?> PublishAsync(
        Guid repositoryId,
        byte[]? content = null,
        CancellationToken cancellationToken = default)
    {
        var body = new MemoryStream(content ?? _fixtureBytes);
        return _service.PublishPackageAsync(repositoryId, body, cancellationToken);
    }

    private PacmanRepository GivenRepository(
        string name,
        User owner,
        bool isPublic,
        IEnumerable<string>? architectures = null) =>
        _dbContext.Add(new PacmanRepository
        {
            Name = name,
            SupportedArchitectures = architectures?.ToList() ?? [Architectures.X86_64],
            IsPublic = isPublic,
            Owner = owner,
            UpdatedAt = DateTimeOffset.UtcNow.AddDays(-1),
        }).Entity;

    /// <summary>
    /// A double for the package libalpm would report for the uploaded file. Every value it returns
    /// is read from a field, so a test can change the version or the architecture between two
    /// publishes.
    /// </summary>
    private IPackage LoadedPackage()
    {
        var package = new Mock<IPackage>();
        package.SetupGet(p => p.Name).Returns(() => _packageName);
        package.SetupGet(p => p.Version).Returns(() => _packageVersion);
        package.SetupGet(p => p.Description).Returns(PackageFixtures.MinimalPackageDescription);
        package.Setup(p => p.GetBase()).Returns(PackageFixtures.MinimalPackageBase);
        package.Setup(p => p.GetUrl()).Returns(PackageFixtures.MinimalPackageUrl);
        package.Setup(p => p.GetArchitecture()).Returns(() => _packageArchitecture);
        package.Setup(p => p.GetPackager()).Returns(PackageFixtures.MinimalPackagePackager);
        package.Setup(p => p.GetInstalledSize()).Returns(PackageFixtures.MinimalPackageInstalledSize);
        package.Setup(p => p.GetDownloadSize()).Returns(_fixtureBytes.Length);
        package.Setup(p => p.GetBuildDate())
            .Returns(DateTimeOffset.FromUnixTimeSeconds(PackageFixtures.MinimalPackageBuildDateUnixSeconds));
        package.Setup(p => p.GetLicenses()).Returns(new List<string> { PackageFixtures.MinimalPackageLicense });
        package.Setup(p => p.GetGroups()).Returns(new List<string> { PackageFixtures.MinimalPackageGroup });

        // AlpmDependency has no public constructor, so the dependency lists are empty here. What
        // publishing does with them is a straight projection; how they are spelled is libalpm's
        // business and is covered by LibAlpmSharp's own tests.
        package.Setup(p => p.GetDependencies()).Returns(new List<AlpmDependency>());
        package.Setup(p => p.GetOptionalDependencies()).Returns(new List<AlpmDependency>());
        package.Setup(p => p.GetMakeDepends()).Returns(new List<AlpmDependency>());
        package.Setup(p => p.GetCheckDepends()).Returns(new List<AlpmDependency>());
        package.Setup(p => p.GetProvides()).Returns(new List<AlpmDependency>());
        package.Setup(p => p.GetConflicts()).Returns(new List<AlpmDependency>());
        package.Setup(p => p.GetReplaces()).Returns(new List<AlpmDependency>());
        return package.Object;
    }

    #endregion
}
