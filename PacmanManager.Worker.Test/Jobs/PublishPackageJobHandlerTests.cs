using LibAlpmSharp;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Moq;
using PacmanManager.Authentication;
using PacmanManager.CliTools;
using PacmanManager.Commands;
using PacmanManager.Entities;
using PacmanManager.Packages;
using PacmanManager.Packages.CliTools;
using PacmanManager.Packages.Infrastructure;
using PacmanManager.Packages.LibAlpm;
using PacmanManager.TestUtils;
using PacmanManager.Worker.Jobs;
using Wolverine;

namespace PacmanManager.Worker.Test.Jobs;

/// <summary>
/// Tests for <see cref="PublishPackageJobHandler"/>, run through the job-tracking handler it closes, as
/// Wolverine runs it.
/// </summary>
/// <remarks>
/// The publisher, the file system and the path resolver are the real ones over a temporary
/// <c>DATA_DIR</c>, since what the handler promises is about which files exist when. libalpm and the
/// CLI tools are doubles.
/// </remarks>
[TestFixture]
public class PublishPackageJobHandlerTests
{
    private string _dataDir = null!;
    private DbContextOptions<PacmanManagerDbContext> _dbOptions = null!;
    private PacmanManagerDbContext _db = null!;
    private Mock<ICliToolRunner> _cliRunner = null!;
    private PackagePathResolver _pathResolver = null!;
    private FaultInjectingFileSystem _fileSystem = null!;
    private PublishPackageJobHandler _handler = null!;

    private User _owner = null!;
    private User _other = null!;
    private PacmanRepository _repository = null!;

    private string _packageVersion = PackageFixtures.MinimalPackageVersion;
    private string _packageArchitecture = PackageFixtures.MinimalPackageArchitecture;
    private bool _packageUnreadable;

    [SetUp]
    public void SetUp()
    {
        _dataDir = Path.Combine(Path.GetTempPath(), $"pacmanmanager-worker-publish-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dataDir);

        _dbOptions = new DbContextOptionsBuilder<PacmanManagerDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;

        using (var seed = new PacmanManagerDbContext(_dbOptions))
        {
            _owner = seed.Add(new User { DisplayName = "owner", NormalizedDisplayName = "owner", Email = "owner@test.com" }).Entity;
            _other = seed.Add(new User { DisplayName = "other", NormalizedDisplayName = "other", Email = "other@test.com" }).Entity;
            _repository = seed.Add(new PacmanRepository
            {
                Name = "mine",
                SupportedArchitectures = [Architectures.X86_64],
                IsPublic = false,
                Owner = _owner,
                UpdatedAt = DateTimeOffset.UtcNow.AddDays(-1),
            }).Entity;
            seed.SaveChanges();
        }

        _packageVersion = PackageFixtures.MinimalPackageVersion;
        _packageArchitecture = PackageFixtures.MinimalPackageArchitecture;
        _packageUnreadable = false;

        _cliRunner = new Mock<ICliToolRunner>();
        GivenRepoAddSucceeds();

        var libAlpm = new Mock<ILibAlpm>();
        libAlpm
            .Setup(a => a.LoadPackageFile(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<int>()))
            .Returns(() => _packageUnreadable ? throw new AlpmException("not a package") : LoadedPackage());

        _pathResolver = new PackagePathResolver(Options.Create(new PacmanConfigSettings { DataDir = _dataDir }));
        _fileSystem = new FaultInjectingFileSystem(new PhysicalFileSystem());

        _db = new PacmanManagerDbContext(_dbOptions);
        var publisher = new PackagePublisher(
            _db,
            _cliRunner.Object,
            _fileSystem,
            _pathResolver,
            Mock.Of<IRepositoryDatabaseLock>(l =>
                l.AcquireAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()) == Task.FromResult(Mock.Of<IDisposable>())),
            new PackageFileReader(new Lazy<ILibAlpm>(() => libAlpm.Object)),
            new TestOutputLogger<PackagePublisher>());
        _handler = new PublishPackageJobHandler(_db, publisher, _fileSystem,
            new TestOutputLogger<PublishPackageJobHandler>());
    }

    [TearDown]
    public void TearDown()
    {
        _db.Dispose();
        if (Directory.Exists(_dataDir))
        {
            Directory.Delete(_dataDir, recursive: true);
        }
    }

    #region Publishing

    [Test]
    public async Task HandleAsync_PublishesTheUpload_AndCompletesTheJobNamingThePackage()
    {
        var upload = GivenUpload();
        var job = await SeedJobAsync(upload, _owner.Id);

        await HandleAsync(job.Id);

        var stored = await ReloadJobAsync(job.Id);
        var package = await PackagesAsync();
        Assert.That(package, Has.Count.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(stored.State, Is.EqualTo(JobState.Completed));
            Assert.That(stored.AffectedEntities.Select(e => (e.EntityType, e.EntityId)),
                Is.EquivalentTo(new[]
                {
                    (JobEntityType.Repository, _repository.Id),
                    (JobEntityType.Package, package[0].Id),
                }));
            Assert.That(package[0].PublisherId, Is.EqualTo(_owner.Id), "The job's user is the publisher.");
            Assert.That(File.Exists(_pathResolver.GetPackageFilePath(_repository.Id, package[0].FileName)), Is.True);
        });
    }

    [Test]
    public async Task HandleAsync_OnceThePublishHasCommitted_DeletesTheUpload()
    {
        var upload = GivenUpload();
        var job = await SeedJobAsync(upload, _owner.Id);

        await HandleAsync(job.Id);

        Assert.That(File.Exists(upload), Is.False);
    }

    [Test]
    public async Task HandleAsync_WhenTheUploadCannotBeDeleted_StillCompletesTheJob()
    {
        var upload = GivenUpload();
        var job = await SeedJobAsync(upload, _owner.Id);
        _fileSystem.FailDeleteOf = upload;

        await HandleAsync(job.Id);

        Assert.Multiple(async () =>
        {
            Assert.That((await ReloadJobAsync(job.Id)).State, Is.EqualTo(JobState.Completed));
            Assert.That(await PackagesAsync(), Has.Count.EqualTo(1));
            Assert.That(File.Exists(upload), Is.True, "Left for the upload cleanup.");
        });
    }

    [Test]
    public async Task HandleAsync_DoesNotCheckPermissionsAgain()
    {
        // The other user may not publish to the owner's private repository, but the job was already
        // scheduled, and that is what the permissions decided.
        var upload = GivenUpload();
        var job = await SeedJobAsync(upload, _other.Id);

        await HandleAsync(job.Id);

        var package = (await PackagesAsync()).Single();
        Assert.Multiple(async () =>
        {
            Assert.That((await ReloadJobAsync(job.Id)).State, Is.EqualTo(JobState.Completed));
            Assert.That(package.PublisherId, Is.EqualTo(_other.Id));
        });
    }

    #endregion

    #region Rejections

    [Test]
    public async Task HandleAsync_ForARepositoryThatNoLongerExists_RejectsTheJob()
    {
        var upload = GivenUpload();
        var job = await SeedJobAsync(upload, _owner.Id, repositoryId: Guid.NewGuid());

        await AssertRejectedAsync(job, upload, "does not exist");
    }

    [Test]
    public async Task HandleAsync_ForAMissingUpload_RejectsTheJob()
    {
        var upload = Path.Combine(_dataDir, "tmp", "package-uploads", "missing.upload");
        var job = await SeedJobAsync(upload, _owner.Id);

        await AssertRejectedAsync(job, upload: null, "does not exist");
    }

    [Test]
    public async Task HandleAsync_ForAnUnreadableUpload_RejectsTheJob()
    {
        var upload = GivenUpload();
        _packageUnreadable = true;
        var job = await SeedJobAsync(upload, _owner.Id);

        await AssertRejectedAsync(job, upload, "could not be read as a pacman package");
    }

    [Test]
    public async Task HandleAsync_ForAnUnsupportedArchitecture_RejectsTheJob()
    {
        var upload = GivenUpload();
        _packageArchitecture = "aarch64";
        var job = await SeedJobAsync(upload, _owner.Id);

        await AssertRejectedAsync(job, upload, "'aarch64'");
    }

    [Test]
    public async Task HandleAsync_ForAVersionNoNewerThanTheStoredBuild_RejectsTheJob()
    {
        await HandleAsync((await SeedJobAsync(GivenUpload(), _owner.Id)).Id);
        _cliRunner.Invocations.Clear();
        var upload = GivenUpload();
        var job = await SeedJobAsync(upload, _owner.Id);

        await AssertRejectedAsync(job, upload, "not older than", expectedPackages: 1);
    }

    [Test]
    public async Task HandleAsync_ForAJobWithNoUser_RejectsTheJob()
    {
        var upload = GivenUpload();
        var job = await SeedJobAsync(upload, userId: null);

        await AssertRejectedAsync(job, upload, "no user");
    }

    #endregion

    #region Retries

    [Test]
    public async Task HandleAsync_AFailureAfterTheCopy_LeavesTheUploadForTheRetry_WhichPublishesIt()
    {
        var upload = GivenUpload();
        var job = await SeedJobAsync(upload, _owner.Id);
        GivenRepoAddFails();

        await Assert.ThrowsAsync<CliToolFailedException>(() => HandleAsync(job.Id, attempt: 1));

        var expectedPath = _pathResolver.GetPackageFilePath(_repository.Id, PackageFixtures.MinimalPackageFileName);
        Assert.Multiple(async () =>
        {
            Assert.That((await ReloadJobAsync(job.Id)).State, Is.EqualTo(JobState.Pending));
            Assert.That(File.Exists(upload), Is.True, "The upload is left in place.");
            Assert.That(File.Exists(expectedPath), Is.False, "The copy is removed.");
            Assert.That(await PackagesAsync(), Is.Empty);
        });

        GivenRepoAddSucceeds();
        await HandleAsync(job.Id, attempt: 2);

        var stored = await ReloadJobAsync(job.Id);
        var package = (await PackagesAsync()).Single();
        Assert.Multiple(() =>
        {
            Assert.That(stored.State, Is.EqualTo(JobState.Completed));
            Assert.That(stored.AffectedEntities.Select(e => (e.EntityType, e.EntityId)),
                Does.Contain((JobEntityType.Package, package.Id)));
            Assert.That(File.Exists(expectedPath), Is.True);
            Assert.That(File.Exists(upload), Is.False);
        });
    }

    #endregion

    #region The actor

    [Test]
    public async Task ActorAccessorFor_AJobWithAUser_IsTheSystemActingForThatUser()
    {
        var actor = await PublishPackageJobHandler.ActorAccessorFor(ViewFor(_owner)).GetActorAsync();

        Assert.Multiple(() =>
        {
            Assert.That(actor.User, Is.SameAs(_owner));
            Assert.That(actor.IsSystem, Is.True);
            Assert.That(actor.Scope, Is.EqualTo(ActorScope.Unrestricted));
        });
    }

    [Test]
    public async Task ActorAccessorFor_AJobWithNoUser_IsTheSystem()
    {
        var actor = await PublishPackageJobHandler.ActorAccessorFor(ViewFor(null)).GetActorAsync();

        Assert.That(actor, Is.SameAs(Actor.System));
    }

    private Job<PublishPackageCommand> ViewFor(User? user) =>
        new(Guid.NewGuid(), user?.Id, user,
            new PublishPackageCommand { RepositoryId = _repository.Id, PackageFilePath = "upload" });

    #endregion

    #region Helpers

    private async Task AssertRejectedAsync(Job job, string? upload, string reason, int expectedPackages = 0)
    {
        var thrown = await Assert.ThrowsAsync<JobRejectedException>(() => HandleAsync(job.Id, attempt: 1));

        var stored = await ReloadJobAsync(job.Id);
        Assert.Multiple(async () =>
        {
            Assert.That(thrown!.Message, Does.Contain(reason));
            Assert.That(stored.State, Is.EqualTo(JobState.Failed), "Failed at once, with retries remaining.");
            Assert.That(stored.Error, Is.EqualTo(thrown.Message));
            Assert.That(await PackagesAsync(), Has.Count.EqualTo(expectedPackages), "Nothing is published.");
            if (upload is not null)
            {
                Assert.That(File.Exists(upload), Is.True, "The upload is left for the upload cleanup.");
            }
        });
        _cliRunner.Verify(
            c => c.RunToolAsync(It.IsAny<ICliTool>(), It.IsAny<ICliOutputHandler>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    private string GivenUpload()
    {
        var directory = Path.Combine(_dataDir, "tmp", "package-uploads");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, $"{Guid.NewGuid():N}.upload");
        File.Copy(PackageFixtures.MinimalPackagePath, path);
        return path;
    }

    private async Task<Job> SeedJobAsync(string uploadPath, Guid? userId, Guid? repositoryId = null)
    {
        var command = new PublishPackageCommand
        {
            RepositoryId = repositoryId ?? _repository.Id,
            PackageFilePath = uploadPath,
        };
        var job = Job.For(command, userId);
        job.AffectedEntities.Add(new JobAffectedEntity
            { JobId = job.Id, EntityType = JobEntityType.Repository, EntityId = command.RepositoryId });

        await using var db = new PacmanManagerDbContext(_dbOptions);
        db.Jobs.Add(job);
        await db.SaveChangesAsync();
        return job;
    }

    private Task HandleAsync(Guid jobId, int attempt = 1)
    {
        var message = new PublishPackageCommand { RepositoryId = Guid.Empty, PackageFilePath = "wire" };
        var envelope = new Envelope(message) { Attempts = attempt };
        envelope.Headers[JobEnvelopeHeaders.JobId] = jobId.ToString();

        // Each delivery is handled in a scope of its own, as Wolverine handles it.
        _db.ChangeTracker.Clear();
        return _handler.HandleAsync(message, envelope, CancellationToken.None);
    }

    private async Task<Job> ReloadJobAsync(Guid id)
    {
        await using var db = new PacmanManagerDbContext(_dbOptions);
        return await db.Jobs.Include(j => j.AffectedEntities).AsNoTracking().SingleAsync(j => j.Id == id);
    }

    private async Task<List<PacmanPackage>> PackagesAsync()
    {
        await using var db = new PacmanManagerDbContext(_dbOptions);
        return await db.PacmanPackages.AsNoTracking().ToListAsync();
    }

    private void GivenRepoAddSucceeds() =>
        _cliRunner
            .Setup(c => c.RunToolAsync(It.IsAny<ICliTool>(), It.IsAny<ICliOutputHandler>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(0);

    private void GivenRepoAddFails() =>
        _cliRunner
            .Setup(c => c.RunToolAsync(It.IsAny<RepoAdd>(), It.IsAny<ICliOutputHandler>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(1);

    /// <summary>
    /// A double for the package libalpm would report for the upload. Its version and architecture are
    /// read from fields, so a test can change them.
    /// </summary>
    private IPackage LoadedPackage()
    {
        var package = new Mock<IPackage>();
        package.SetupGet(p => p.Name).Returns(PackageFixtures.MinimalPackageName);
        package.SetupGet(p => p.Version).Returns(() => _packageVersion);
        package.SetupGet(p => p.Description).Returns(PackageFixtures.MinimalPackageDescription);
        package.Setup(p => p.GetBase()).Returns(PackageFixtures.MinimalPackageBase);
        package.Setup(p => p.GetUrl()).Returns(PackageFixtures.MinimalPackageUrl);
        package.Setup(p => p.GetArchitecture()).Returns(() => _packageArchitecture);
        package.Setup(p => p.GetPackager()).Returns(PackageFixtures.MinimalPackagePackager);
        package.Setup(p => p.GetInstalledSize()).Returns(PackageFixtures.MinimalPackageInstalledSize);
        package.Setup(p => p.GetBuildDate())
            .Returns(DateTimeOffset.FromUnixTimeSeconds(PackageFixtures.MinimalPackageBuildDateUnixSeconds));
        package.Setup(p => p.GetLicenses()).Returns(new List<string> { PackageFixtures.MinimalPackageLicense });
        package.Setup(p => p.GetGroups()).Returns(new List<string> { PackageFixtures.MinimalPackageGroup });
        package.Setup(p => p.GetDependencies()).Returns(new List<AlpmDependency>());
        package.Setup(p => p.GetOptionalDependencies()).Returns(new List<AlpmDependency>());
        package.Setup(p => p.GetMakeDepends()).Returns(new List<AlpmDependency>());
        package.Setup(p => p.GetCheckDepends()).Returns(new List<AlpmDependency>());
        package.Setup(p => p.GetProvides()).Returns(new List<AlpmDependency>());
        package.Setup(p => p.GetConflicts()).Returns(new List<AlpmDependency>());
        package.Setup(p => p.GetReplaces()).Returns(new List<AlpmDependency>());
        return package.Object;
    }

    /// <summary>
    /// The real file system, with one file made undeletable.
    /// </summary>
    private sealed class FaultInjectingFileSystem(IFileSystem inner) : IFileSystem
    {
        /// <summary>The one path whose deletion throws. Null leaves every delete alone.</summary>
        public string? FailDeleteOf { get; set; }

        public bool Exists(string path) => inner.Exists(path);

        public bool DirectoryExists(string path) => inner.DirectoryExists(path);

        public void Delete(string path)
        {
            if (FailDeleteOf is not null && string.Equals(path, FailDeleteOf, StringComparison.Ordinal))
            {
                throw new IOException($"'{path}' cannot be deleted, as this test asked.");
            }

            inner.Delete(path);
        }

        public Stream OpenRead(string path) => inner.OpenRead(path);

        public DateTimeOffset GetLastWriteTimeUtc(string path) => inner.GetLastWriteTimeUtc(path);

        public Stream OpenWrite(string path) => inner.OpenWrite(path);

        public void Move(string sourcePath, string destinationPath, bool overwrite = false) =>
            inner.Move(sourcePath, destinationPath, overwrite);

        public void Copy(string sourcePath, string destinationPath, bool overwrite = false) =>
            inner.Copy(sourcePath, destinationPath, overwrite);

        public void CreateDirectory(string path) => inner.CreateDirectory(path);

        public void DeleteDirectory(string path) => inner.DeleteDirectory(path);

        public IEnumerable<string> EnumerateFiles(string path) => inner.EnumerateFiles(path);
    }

    #endregion
}
