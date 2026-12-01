using System.Security.Cryptography;
using LibAlpmSharp;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Moq;
using PacmanManager.CliTools;
using PacmanManager.Entities;
using PacmanManager.Packages.CliTools;
using PacmanManager.Packages.Exceptions;
using PacmanManager.Packages.Infrastructure;
using PacmanManager.Packages.LibAlpm;
using PacmanManager.TestUtils;

namespace PacmanManager.Packages.Test;

/// <summary>
/// Tests for <see cref="PackagePublisher.PublishAsync"/>.
/// </summary>
/// <remarks>
/// <para>
/// The file system and the path resolver are the real ones over a
/// temporary <c>DATA_DIR</c>, because most of what publishing promises is about which files exist
/// when: a mocked <see cref="IFileSystem"/> would let a rollback that never deleted anything pass.
/// libalpm and the CLI tools are doubles, since the point of each test is what the publisher does
/// with what they report.
/// </para>
/// <para>
/// The uploaded bytes are the committed fixture package, so the compression sniffing that names the
/// stored file is exercised for real and the checksums have something to be right about.
/// </para>
/// </remarks>
[TestFixture]
public class PackagePublisherPublishTests
{
    private string _dataDir = null!;
    private FailingCommitDbContext _dbContext = null!;
    private Mock<ICliToolRunner> _cliRunner = null!;
    private Mock<ILibAlpm> _libAlpm = null!;
    private PackagePathResolver _pathResolver = null!;
    private PackagePublisher _publisher = null!;

    /// <summary>The user each publish records as its publisher.</summary>
    private User _publishingUser = null!;

    /// <summary>Where the most recent publish's upload was written.</summary>
    private string _lastUploadPath = null!;

    private User _owner = null!;
    private User _other = null!;
    private PacmanRepository _repository = null!;

    private byte[] _fixtureBytes = null!;
    private string _fixtureSha256 = null!;
    private string _fixtureMd5 = null!;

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
        _dbContext = new FailingCommitDbContext(options);

        _owner = _dbContext.Add(new User { DisplayName = "owner", NormalizedDisplayName = "owner", Email = "owner@test.com" }).Entity;
        _other = _dbContext.Add(new User { DisplayName = "somebody else", NormalizedDisplayName = "somebody else", Email = "other@test.com" }).Entity;
        _dbContext.SaveChanges();

        _repository = GivenRepository("mine", _owner, isPublic: false);
        _dbContext.SaveChanges();

        _fixtureBytes = File.ReadAllBytes(PackageFixtures.MinimalPackagePath);
        _fixtureSha256 = Convert.ToHexStringLower(SHA256.HashData(_fixtureBytes));
        _fixtureMd5 = Convert.ToHexStringLower(MD5.HashData(_fixtureBytes));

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

        _publishingUser = _owner;
        _publisher = new PackagePublisher(
            _dbContext,
            _cliRunner.Object,
            new PhysicalFileSystem(),
            _pathResolver,
            new NoOpRepositoryDatabaseLock(),
            new PackageFileReader(new Lazy<ILibAlpm>(() => _libAlpm.Object)),
            new TestOutputLogger<PackagePublisher>());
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

    #region The happy path

    [Test]
    public async Task PublishAsync_ReportsANewPackageAsCreated()
    {
        // Act
        var result = await PublishAsync();

        // Assert
        Assert.Multiple(() =>
        {
            Assert.That(result, Is.Not.Null);
            Assert.That(result!.Created, Is.True, "A package new to its repository is a 201.");
            Assert.That(result.Package.Name, Is.EqualTo(PackageFixtures.MinimalPackageName));
            Assert.That(result.Package.Version, Is.EqualTo(PackageFixtures.MinimalPackageVersion));
            Assert.That(result.Package.RepositoryId, Is.EqualTo(_repository.Id));
            Assert.That(result.Package.Publisher.Id, Is.EqualTo(_owner.Id));
        });
    }

    [Test]
    public async Task PublishAsync_StoresTheMetadataLibalpmReported()
    {
        // Act
        await PublishAsync();

        // Assert
        var stored = await _dbContext.PacmanPackages.SingleAsync();
        Assert.Multiple(() =>
        {
            Assert.That(stored.Description, Is.EqualTo(PackageFixtures.MinimalPackageDescription));
            Assert.That(stored.Base, Is.EqualTo(PackageFixtures.MinimalPackageBase));
            Assert.That(stored.Url, Is.EqualTo(PackageFixtures.MinimalPackageUrl));
            Assert.That(stored.Packager, Is.EqualTo(PackageFixtures.MinimalPackagePackager));
            Assert.That(stored.InstalledSize, Is.EqualTo(PackageFixtures.MinimalPackageInstalledSize));
            Assert.That(stored.Licenses, Is.EqualTo(new[] { PackageFixtures.MinimalPackageLicense }));
            Assert.That(stored.Groups, Is.EqualTo(new[] { PackageFixtures.MinimalPackageGroup }));
            Assert.That(stored.CompressedSize, Is.EqualTo(_fixtureBytes.Length),
                "The compressed size is the length of the file actually stored.");
        });
    }

    [Test]
    public async Task PublishAsync_StoresTheChecksumsOfTheUpload()
    {
        // libalpm reports no checksums for a package loaded off disk, so both are the ones measured
        // over the upload rather than read back.
        // Act
        await PublishAsync();

        // Assert
        var stored = await _dbContext.PacmanPackages.SingleAsync();
        Assert.Multiple(() =>
        {
            Assert.That(stored.Sha256Sum, Is.EqualTo(_fixtureSha256));
            Assert.That(stored.Md5Sum, Is.EqualTo(_fixtureMd5));
        });
    }

    [Test]
    public async Task PublishAsync_StoresTheFileUnderADerivedName_AndAddsItToTheDatabase()
    {
        // Act
        var result = await PublishAsync();

        // Assert
        var expectedPath = _pathResolver.GetPackageFilePath(_repository.Id, result!.Package.FileName);
        Assert.Multiple(() =>
        {
            Assert.That(result.Package.FileName, Is.EqualTo(PackageFixtures.MinimalPackageFileName),
                "The stored name comes from the metadata and the sniffed compression.");
            Assert.That(File.Exists(expectedPath), Is.True);
            Assert.That(File.ReadAllBytes(expectedPath), Is.EqualTo(_fixtureBytes));
        });

        VerifyRepoAdd(expectedPath, Times.Once());
    }

    [Test]
    public async Task PublishAsync_TouchesTheRepositorysOwnTimestamp()
    {
        // Arrange
        var before = _repository.UpdatedAt;

        // Act
        await PublishAsync();

        // Assert
        var repository = await _dbContext.PacmanRepositories.SingleAsync(r => r.Id == _repository.Id);
        Assert.That(repository.UpdatedAt, Is.GreaterThan(before), "Its contents changed, so it did too.");
    }

    [Test]
    public async Task PublishAsync_CopiesTheUploadIntoTheRepository_LeavingItInPlace()
    {
        // Act
        var result = await PublishAsync();

        // Assert
        var storedPath = _pathResolver.GetPackageFilePath(_repository.Id, result.Package.FileName);
        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(_lastUploadPath), Is.True, "The upload is copied, not moved.");
            Assert.That(File.ReadAllBytes(storedPath), Is.EqualTo(_fixtureBytes));
        });
    }

    [Test]
    public async Task PublishAsync_RepoAddFailure_LeavesTheUploadInPlace()
    {
        // Arrange
        GivenRepoAddFails(stdErr: "==> ERROR: could not read the package");

        // Act & Assert
        await Assert.ThrowsAsync<CliToolFailedException>(async () => await PublishAsync());
        Assert.That(File.Exists(_lastUploadPath), Is.True, "A retry starts again from the same file.");
    }

    #endregion

    #region Publishing by id

    [Test]
    public async Task PublishAsyncById_PublishesTheUpload_MeasuringItItself()
    {
        // Arrange
        var uploadPath = GivenUpload(_fixtureBytes);

        // Act
        var result = await _publisher.PublishAsync(_repository.Id, _publishingUser, uploadPath);

        // Assert
        var stored = await _dbContext.PacmanPackages.SingleAsync();
        Assert.Multiple(() =>
        {
            Assert.That(result.Created, Is.True);
            Assert.That(stored.Id, Is.EqualTo(result.Package.Id));
            Assert.That(stored.Sha256Sum, Is.EqualTo(_fixtureSha256));
            Assert.That(stored.Md5Sum, Is.EqualTo(_fixtureMd5));
            Assert.That(stored.CompressedSize, Is.EqualTo(_fixtureBytes.Length));
            Assert.That(stored.PublisherId, Is.EqualTo(_publishingUser.Id));
            Assert.That(File.Exists(uploadPath), Is.True, "The upload is copied, not moved.");
        });
        VerifyRepoAdd(_pathResolver.GetPackageFilePath(_repository.Id, stored.FileName), Times.Once());
    }

    [Test]
    public async Task PublishAsyncById_ForARepositoryThatDoesNotExist_ThrowsWithoutPublishing()
    {
        // Arrange
        var uploadPath = GivenUpload(_fixtureBytes);
        var missing = Guid.NewGuid();

        // Act & Assert
        var thrown = await Assert.ThrowsAsync<RepositoryNotFoundException>(
            async () => await _publisher.PublishAsync(missing, _publishingUser, uploadPath));
        Assert.That(thrown!.RepositoryId, Is.EqualTo(missing));
        Assert.That(_dbContext.PacmanPackages.Any(), Is.False);
        VerifyNoDatabaseToolRan();
    }

    [Test]
    public async Task PublishAsyncById_ForAnUploadThatDoesNotExist_ThrowsWithoutPublishing()
    {
        // Arrange
        var uploadPath = Path.Combine(_dataDir, "tmp", "missing.upload");

        // Act & Assert
        var thrown = await Assert.ThrowsAsync<PackageUploadNotFoundException>(
            async () => await _publisher.PublishAsync(_repository.Id, _publishingUser, uploadPath));
        Assert.That(thrown!.Path, Is.EqualTo(uploadPath));
        Assert.That(_dbContext.PacmanPackages.Any(), Is.False);
        VerifyNoDatabaseToolRan();
    }

    [Test]
    public async Task PublishAsyncById_ChecksTheVersionAsPublishingDoes()
    {
        // Arrange
        await PublishAsync();
        _cliRunner.Invocations.Clear();
        var uploadPath = GivenUpload(_fixtureBytes);

        // Act & Assert
        await Assert.ThrowsAsync<PackageNotNewerException>(
            async () => await _publisher.PublishAsync(_repository.Id, _publishingUser, uploadPath));
        VerifyNoDatabaseToolRan();
    }

    [Test]
    public async Task PublishAsyncById_TakesTheRepositorysLock()
    {
        // Arrange
        var databaseLock = new Mock<IRepositoryDatabaseLock>();
        databaseLock
            .Setup(l => l.AcquireAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Mock.Of<IDisposable>());
        var publisher = new PackagePublisher(
            _dbContext,
            _cliRunner.Object,
            new PhysicalFileSystem(),
            _pathResolver,
            databaseLock.Object,
            new PackageFileReader(new Lazy<ILibAlpm>(() => _libAlpm.Object)),
            new TestOutputLogger<PackagePublisher>());
        var missing = Guid.NewGuid();

        // Act & Assert: even a repository that turns out not to exist is looked for under its lock.
        await Assert.ThrowsAsync<RepositoryNotFoundException>(
            async () => await publisher.PublishAsync(missing, _publishingUser, GivenUpload(_fixtureBytes)));
        databaseLock.Verify(l => l.AcquireAsync(missing, It.IsAny<CancellationToken>()), Times.Once);
    }

    #endregion

    #region Replacement

    [Test]
    public async Task PublishAsync_ReplacingAPackage_UpdatesItInPlaceAndReportsItAsNotCreated()
    {
        // Arrange
        var first = await PublishAsync();

        // Somebody else publishes the replacement, as a system actor on their behalf would.
        _publishingUser = _other;
        _packageVersion = PackageFixtures.UpgradePackageVersion;

        // Act
        var second = await PublishAsync();

        // Assert
        var stored = await _dbContext.PacmanPackages.SingleAsync();
        Assert.Multiple(() =>
        {
            Assert.That(second!.Created, Is.False, "Replacing an existing package is a 200.");
            Assert.That(stored.Id, Is.EqualTo(first!.Package.Id), "A replacement keeps the package's id.");
            Assert.That(stored.CreatedAt, Is.EqualTo(first.Package.CreatedAt),
                "CreatedAt records when the package first appeared here, not when it was last pushed.");
            Assert.That(stored.Version, Is.EqualTo(PackageFixtures.UpgradePackageVersion));
            Assert.That(stored.PublisherId, Is.EqualTo(_other.Id),
                "The publisher is whoever pushed it last.");
            Assert.That(stored.UpdatedAt, Is.GreaterThanOrEqualTo(first.Package.UpdatedAt));
        });
    }

    [Test]
    public async Task PublishAsync_ReplacingAPackage_RemovesTheSupersededFileAfterTheCommit()
    {
        // Arrange
        var first = await PublishAsync();
        var previousPath = _pathResolver.GetPackageFilePath(_repository.Id, first!.Package.FileName);
        _packageVersion = PackageFixtures.UpgradePackageVersion;

        // Act
        var second = await PublishAsync();

        // Assert
        var currentPath = _pathResolver.GetPackageFilePath(_repository.Id, second!.Package.FileName);
        Assert.Multiple(() =>
        {
            Assert.That(currentPath, Is.Not.EqualTo(previousPath));
            Assert.That(File.Exists(currentPath), Is.True);
            Assert.That(File.Exists(previousPath), Is.False, "The superseded file is unreferenced once committed.");
        });
    }

    [Test]
    public async Task PublishAsync_RejectsARepublishOfTheVersionAlreadyThere()
    {
        // The bytes of a published version are bytes a client may already have downloaded and
        // checksummed against the database it synced, so a rebuild arrives under a new version
        // rather than overwriting them.
        // Arrange
        var first = await PublishAsync();
        _cliRunner.Invocations.Clear();

        // Act & Assert
        var thrown = await Assert.ThrowsAsync<PackageNotNewerException>(async () => await PublishAsync());

        var storedPath = _pathResolver.GetPackageFilePath(_repository.Id, first!.Package.FileName);
        Assert.Multiple(() =>
        {
            Assert.That(thrown!.PublishedVersion, Is.EqualTo(PackageFixtures.MinimalPackageVersion));
            Assert.That(thrown.OfferedVersion, Is.EqualTo(PackageFixtures.MinimalPackageVersion));
            Assert.That(File.ReadAllBytes(storedPath), Is.EqualTo(_fixtureBytes),
                "The published file is left exactly as it was.");
            Assert.That(_dbContext.PacmanPackages.Single().Version,
                Is.EqualTo(PackageFixtures.MinimalPackageVersion));
        });

        VerifyNoDatabaseToolRan();
    }

    [Test]
    public async Task PublishAsync_RejectsAVersionOlderThanTheOneAlreadyThere()
    {
        // Pacman has no rollback, so a repository never moves backwards either.
        // Arrange
        await PublishAsync();
        _packageVersion = "1.2.3-3";

        // Act & Assert
        var thrown = await Assert.ThrowsAsync<PackageNotNewerException>(async () => await PublishAsync());
        Assert.Multiple(() =>
        {
            Assert.That(thrown!.OfferedVersion, Is.EqualTo("1.2.3-3"));
            Assert.That(_dbContext.PacmanPackages.Single().Version,
                Is.EqualTo(PackageFixtures.MinimalPackageVersion));
        });
    }

    [Test]
    public async Task PublishAsync_OrdersVersionsTheWayPacmanDoes()
    {
        // Arrange
        _packageVersion = "1.9-1";
        await PublishAsync();
        _packageVersion = "1.10-1";

        // Act
        var second = await PublishAsync();

        // Assert
        Assert.That(second!.Package.Version, Is.EqualTo("1.10-1"),
            "1.10 is newer than 1.9; comparing the versions as strings would refuse this.");
    }

    #endregion

    #region Architectures

    // x86_64 is the only architecture the wire model lets a repository support today, but nothing
    // below the wire model assumes that, so these seed a repository supporting two directly.

    [Test]
    public async Task PublishAsync_AnArchitectureSpecificPackage_LandsInItsOwnArchitecturesDatabaseOnly()
    {
        // Arrange
        var repository = GivenMultiArchitectureRepository();

        // Act
        var result = await PublishAsync(repository.Id);

        // Assert
        var storedPath = _pathResolver.GetPackageFilePath(repository.Id, result!.Package.FileName);
        VerifyRepoAddInto(Architectures.X86_64, storedPath, Times.Once());
        VerifyRepoAddInto("aarch64", storedPath, Times.Never());
    }

    [Test]
    public async Task PublishAsync_AnAnyPackage_LandsInEverySupportedArchitecturesDatabase_AndIsStoredOnce()
    {
        // Arrange
        var repository = GivenMultiArchitectureRepository();
        _packageArchitecture = Architectures.Any;

        // Act
        var result = await PublishAsync(repository.Id);

        // Assert
        var storedPath = _pathResolver.GetPackageFilePath(repository.Id, result!.Package.FileName);
        VerifyRepoAddInto(Architectures.X86_64, storedPath, Times.Once());
        VerifyRepoAddInto("aarch64", storedPath, Times.Once());
        Assert.Multiple(() =>
        {
            Assert.That(_dbContext.PacmanPackages.Count(p => p.RepositoryId == repository.Id), Is.EqualTo(1),
                "One row, however many databases list it.");
            Assert.That(Directory.GetFiles(_pathResolver.GetRepositoryDirectory(repository.Id)),
                Is.EqualTo(new[] { storedPath }), "One file, added to every database from the same path.");
        });
    }

    [Test]
    public async Task PublishAsync_HoldsBuildsOfOneNameForTwoArchitectures_AsTwoPackages()
    {
        // A build for a different architecture is a different package rather than a re-push of the
        // same one, so it is allowed to carry the version it was built with.
        // Arrange
        var repository = GivenMultiArchitectureRepository();
        var first = await PublishAsync(repository.Id);
        _packageArchitecture = "aarch64";

        // Act
        var second = await PublishAsync(repository.Id);

        // Assert
        var stored = await _dbContext.PacmanPackages.Where(p => p.RepositoryId == repository.Id).ToListAsync();
        Assert.Multiple(() =>
        {
            Assert.That(second!.Created, Is.True, "A build for another architecture is a new package.");
            Assert.That(second.Package.Id, Is.Not.EqualTo(first!.Package.Id));
            Assert.That(stored.Select(p => p.Architecture), Is.EquivalentTo(new[] { Architectures.X86_64, "aarch64" }));
            Assert.That(stored.Select(p => p.Version).Distinct(),
                Is.EqualTo(new[] { PackageFixtures.MinimalPackageVersion }));
        });

        var secondPath = _pathResolver.GetPackageFilePath(repository.Id, second!.Package.FileName);
        VerifyRepoAddInto("aarch64", secondPath, Times.Once());
        VerifyRepoAddInto(Architectures.X86_64, secondPath, Times.Never());
    }

    [Test]
    public async Task PublishAsync_AnAnyBuild_ReplacesEveryArchitectureSpecificBuildOfTheSameName()
    {
        // Arrange
        var repository = GivenMultiArchitectureRepository();
        var x86 = await PublishAsync(repository.Id);
        _packageArchitecture = "aarch64";
        var arm = await PublishAsync(repository.Id);
        _cliRunner.Invocations.Clear();
        _packageArchitecture = Architectures.Any;
        _packageVersion = PackageFixtures.UpgradePackageVersion;

        // Act
        var result = await PublishAsync(repository.Id);

        // Assert
        var anyPath = _pathResolver.GetPackageFilePath(repository.Id, result!.Package.FileName);
        var stored = await _dbContext.PacmanPackages.Where(p => p.RepositoryId == repository.Id).ToListAsync();
        Assert.Multiple(() =>
        {
            Assert.That(stored.Select(p => p.Architecture), Is.EqualTo(new[] { Architectures.Any }),
                "The any build is the only build of the name left.");
            Assert.That(Directory.GetFiles(_pathResolver.GetRepositoryDirectory(repository.Id)),
                Is.EqualTo(new[] { anyPath }), "The replaced builds' files are gone.");
            Assert.That(File.Exists(_pathResolver.GetPackageFilePath(repository.Id, x86!.Package.FileName)), Is.False);
            Assert.That(File.Exists(_pathResolver.GetPackageFilePath(repository.Id, arm!.Package.FileName)), Is.False);
        });

        // repo-add replaces an entry of the same name, and the any build goes into both databases,
        // so neither needs an explicit repo-remove.
        VerifyRepoAddInto(Architectures.X86_64, anyPath, Times.Once());
        VerifyRepoAddInto("aarch64", anyPath, Times.Once());
        VerifyRepoRemoveFrom(Architectures.X86_64, PackageFixtures.MinimalPackageName, Times.Never());
        VerifyRepoRemoveFrom("aarch64", PackageFixtures.MinimalPackageName, Times.Never());
    }

    [Test]
    public async Task PublishAsync_AnArchitectureSpecificBuild_ReplacesTheAnyBuild_InEveryDatabase()
    {
        // Arrange
        var repository = GivenMultiArchitectureRepository();
        _packageArchitecture = Architectures.Any;
        var any = await PublishAsync(repository.Id);
        _cliRunner.Invocations.Clear();
        _packageArchitecture = Architectures.X86_64;
        _packageVersion = PackageFixtures.UpgradePackageVersion;

        // Act
        var result = await PublishAsync(repository.Id);

        // Assert
        var x86Path = _pathResolver.GetPackageFilePath(repository.Id, result!.Package.FileName);
        var stored = await _dbContext.PacmanPackages.Where(p => p.RepositoryId == repository.Id).ToListAsync();
        Assert.Multiple(() =>
        {
            Assert.That(result.Created, Is.True, "A build for a new architecture is a new package row.");
            Assert.That(stored.Select(p => p.Architecture), Is.EqualTo(new[] { Architectures.X86_64 }),
                "Only the new architecture specific build is left.");
            Assert.That(File.Exists(_pathResolver.GetPackageFilePath(repository.Id, any!.Package.FileName)), Is.False,
                "The any build's file is gone.");
            Assert.That(File.Exists(x86Path), Is.True);
        });

        VerifyRepoAddInto(Architectures.X86_64, x86Path, Times.Once());
        VerifyRepoAddInto("aarch64", x86Path, Times.Never());
        VerifyRepoRemoveFrom("aarch64", PackageFixtures.MinimalPackageName, Times.Once(),
            "The any build leaves the architecture the new build is not listed in.");
        VerifyRepoRemoveFrom(Architectures.X86_64, PackageFixtures.MinimalPackageName, Times.Never());
    }

    [TestCase(Architectures.Any, Architectures.X86_64)]
    [TestCase(Architectures.X86_64, Architectures.Any)]
    public async Task PublishAsync_ReplacingAcrossArchitectures_StillHasToMoveTheVersionForward(
        string published, string offered)
    {
        // Arrange
        var repository = GivenMultiArchitectureRepository();
        _packageArchitecture = published;
        _packageVersion = PackageFixtures.UpgradePackageVersion;
        await PublishAsync(repository.Id);
        _cliRunner.Invocations.Clear();
        _packageArchitecture = offered;
        _packageVersion = PackageFixtures.MinimalPackageVersion;

        // Act & Assert
        var thrown = await Assert.ThrowsAsync<PackageNotNewerException>(async () => await PublishAsync(repository.Id));

        Assert.Multiple(() =>
        {
            Assert.That(thrown!.Architecture, Is.EqualTo(published));
            Assert.That(_dbContext.PacmanPackages.Select(p => p.Architecture), Is.EqualTo(new[] { published }));
        });
        VerifyNoDatabaseToolRan();
    }

    [Test]
    public async Task PublishAsync_CommitFailure_WhenASpecificBuildReplacesAnAnyBuild_RestoresTheAnyBuildEverywhere()
    {
        // Arrange
        var repository = GivenMultiArchitectureRepository();
        _packageArchitecture = Architectures.Any;
        var any = PublishAsync(repository.Id).GetAwaiter().GetResult();
        var anyPath = _pathResolver.GetPackageFilePath(repository.Id, any!.Package.FileName);
        _cliRunner.Invocations.Clear();
        _packageArchitecture = Architectures.X86_64;
        _packageVersion = PackageFixtures.UpgradePackageVersion;
        _dbContext.FailNextCommit = true;

        // Act & Assert
        await Assert.ThrowsAsync<CommitFailedException>(async () => await PublishAsync(repository.Id));

        Assert.Multiple(() =>
        {
            Assert.That(_dbContext.PacmanPackages.Select(p => p.Architecture), Is.EqualTo(new[] { Architectures.Any }));
            Assert.That(Directory.GetFiles(_pathResolver.GetRepositoryDirectory(repository.Id)),
                Is.EqualTo(new[] { anyPath }), "The any file stays and the new file goes.");
        });
        VerifyRepoRemoveFrom(Architectures.X86_64, PackageFixtures.MinimalPackageName, Times.Once());
        VerifyRepoAddInto(Architectures.X86_64, anyPath, Times.Once());
        VerifyRepoAddInto("aarch64", anyPath, Times.Once());
    }

    [Test]
    public async Task PublishAsync_CommitFailure_WhenAnAnyBuildReplacesSpecificBuilds_RestoresEachOne()
    {
        // Arrange
        var repository = GivenMultiArchitectureRepository();
        var x86 = PublishAsync(repository.Id).GetAwaiter().GetResult();
        _packageArchitecture = "aarch64";
        var arm = PublishAsync(repository.Id).GetAwaiter().GetResult();
        var x86Path = _pathResolver.GetPackageFilePath(repository.Id, x86!.Package.FileName);
        var armPath = _pathResolver.GetPackageFilePath(repository.Id, arm!.Package.FileName);
        _cliRunner.Invocations.Clear();
        _packageArchitecture = Architectures.Any;
        _packageVersion = PackageFixtures.UpgradePackageVersion;
        _dbContext.FailNextCommit = true;

        // Act & Assert
        await Assert.ThrowsAsync<CommitFailedException>(async () => await PublishAsync(repository.Id));

        Assert.Multiple(() =>
        {
            Assert.That(_dbContext.PacmanPackages.Select(p => p.Architecture),
                Is.EquivalentTo(new[] { Architectures.X86_64, "aarch64" }));
            Assert.That(Directory.GetFiles(_pathResolver.GetRepositoryDirectory(repository.Id)),
                Is.EquivalentTo(new[] { x86Path, armPath }));
        });
        VerifyRepoAddInto(Architectures.X86_64, x86Path, Times.Once());
        VerifyRepoAddInto("aarch64", armPath, Times.Once());
        VerifyRepoAddInto("aarch64", x86Path, Times.Never());
        VerifyRepoAddInto(Architectures.X86_64, armPath, Times.Never());
    }

    [Test]
    public async Task PublishAsync_ReplacesAnAnyBuild_InEverySupportedArchitecturesDatabase()
    {
        // Arrange
        var repository = GivenMultiArchitectureRepository();
        _packageArchitecture = Architectures.Any;
        var first = await PublishAsync(repository.Id);
        _packageVersion = PackageFixtures.UpgradePackageVersion;
        _cliRunner.Invocations.Clear();

        // Act
        var second = await PublishAsync(repository.Id);

        // Assert
        var storedPath = _pathResolver.GetPackageFilePath(repository.Id, second!.Package.FileName);
        Assert.Multiple(() =>
        {
            Assert.That(second.Created, Is.False);
            Assert.That(second.Package.Id, Is.EqualTo(first!.Package.Id));
        });
        VerifyRepoAddInto(Architectures.X86_64, storedPath, Times.Once());
        VerifyRepoAddInto("aarch64", storedPath, Times.Once());
    }

    [Test]
    public async Task PublishAsync_RepoAddFailureForALaterArchitecture_UndoesTheEarlierOnes()
    {
        // An any package goes into each database in turn. If the second refuses it, the first
        // already names a file the failed publish is about to delete, so its entry has to go too.
        // Arrange
        var repository = GivenMultiArchitectureRepository();
        _packageArchitecture = Architectures.Any;
        _cliRunner
            .Setup(c => c.RunToolAsync(
                It.Is<ICliTool>(t => t is RepoAdd && t.WorkingDirectory.EndsWith("/aarch64")),
                It.IsAny<ICliOutputHandler>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(1);

        // Act & Assert
        await Assert.ThrowsAsync<CliToolFailedException>(async () => await PublishAsync(repository.Id));

        VerifyRepoRemoveFrom(Architectures.X86_64, PackageFixtures.MinimalPackageName, Times.Once());
        VerifyRepoRemoveFrom("aarch64", PackageFixtures.MinimalPackageName, Times.Never());
        Assert.Multiple(() =>
        {
            Assert.That(_dbContext.PacmanPackages.Any(), Is.False);
            Assert.That(Directory.GetFiles(_pathResolver.GetRepositoryDirectory(repository.Id)), Is.Empty,
                "The file goes too, since no database names it any more.");
        });
    }

    #endregion

    #region Validation

    [Test]
    public async Task PublishAsync_RejectsAPackageBuiltForAnotherArchitecture()
    {
        // Arrange
        _packageArchitecture = "aarch64";

        // Act & Assert
        var thrown = await Assert.ThrowsAsync<PackageArchitectureMismatchException>(async () => await PublishAsync());
        Assert.Multiple(() =>
        {
            Assert.That(thrown!.PackageArchitecture, Is.EqualTo("aarch64"));
            Assert.That(thrown.RepositoryArchitectures, Is.EqualTo(new[] { Architectures.X86_64 }));
            Assert.That(_dbContext.PacmanPackages.Any(), Is.False, "Nothing is stored for a rejected upload.");
            Assert.That(Directory.Exists(_pathResolver.GetRepositoryDirectory(_repository.Id)), Is.False);
        });

        VerifyNoDatabaseToolRan();
    }

    [Test]
    public async Task PublishAsync_AcceptsAnArchitectureIndependentPackage()
    {
        // Arrange
        _packageArchitecture = Architectures.Any;

        // Act
        var result = await PublishAsync();

        // Assert
        Assert.That(result!.Package.Architecture, Is.EqualTo(Architectures.Any),
            "A repository serves its own architectures and 'any'.");
    }

    [Test]
    public async Task PublishAsync_RejectsAFileThatIsNotInASupportedCompressionFormat()
    {
        // The stored file's extension comes from the sniffed compression, so a file with no
        // recognised magic has no name to be stored under.
        // Act & Assert
        await Assert.ThrowsAsync<UnsupportedPackageCompressionException>(
            async () => await PublishAsync(content: "not a package at all"u8.ToArray()));
        Assert.That(_dbContext.PacmanPackages.Any(), Is.False);
    }

    [Test]
    public async Task PublishAsync_RejectsMetadataThatCouldNotNameAFile()
    {
        // Arrange
        _packageName = "../../etc/passwd";

        // Act & Assert
        await Assert.ThrowsAsync<InvalidPackageMetadataException>(async () => await PublishAsync());
        Assert.That(_dbContext.PacmanPackages.Any(), Is.False);
    }

    #endregion

    #region Validating without publishing

    [Test]
    public async Task ValidateAsync_AcceptsAPublishableUpload_WithoutPublishingIt()
    {
        // Arrange
        var uploadPath = GivenUpload(_fixtureBytes);

        // Act
        await _publisher.ValidateAsync(_repository, uploadPath);

        // Assert
        Assert.Multiple(() =>
        {
            Assert.That(_dbContext.PacmanPackages.Any(), Is.False, "Nothing is stored.");
            Assert.That(Directory.Exists(_pathResolver.GetRepositoryDirectory(_repository.Id)), Is.False,
                "Nothing is copied into the repository.");
            Assert.That(File.ReadAllBytes(uploadPath), Is.EqualTo(_fixtureBytes), "The upload is left as it was.");
        });
        VerifyNoDatabaseToolRan();
    }

    [Test]
    public async Task ValidateAsync_RejectsAFileLibAlpmCannotRead()
    {
        // Arrange
        _libAlpm
            .Setup(a => a.LoadPackageFile(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<int>()))
            .Throws(new AlpmException("not a package"));
        var uploadPath = GivenUpload(_fixtureBytes);

        // Act & Assert
        await Assert.ThrowsAsync<UnreadablePackageException>(async () => await _publisher.ValidateAsync(_repository, uploadPath));
    }

    [Test]
    public async Task ValidateAsync_RejectsAFileThatIsNotInASupportedCompressionFormat()
    {
        // Arrange
        var uploadPath = GivenUpload("not a package at all"u8.ToArray());

        // Act & Assert
        await Assert.ThrowsAsync<UnsupportedPackageCompressionException>(
            async () => await _publisher.ValidateAsync(_repository, uploadPath));
    }

    [Test]
    public async Task ValidateAsync_RejectsAPackageBuiltForAnArchitectureTheRepositoryDoesNotServe()
    {
        // Arrange
        _packageArchitecture = "aarch64";
        var uploadPath = GivenUpload(_fixtureBytes);

        // Act & Assert
        await Assert.ThrowsAsync<PackageArchitectureMismatchException>(
            async () => await _publisher.ValidateAsync(_repository, uploadPath));
    }

    [Test]
    public async Task ValidateAsync_RejectsTheVersionAlreadyPublished()
    {
        // Arrange
        await PublishAsync();
        var uploadPath = GivenUpload(_fixtureBytes);

        // Act & Assert
        await Assert.ThrowsAsync<PackageNotNewerException>(async () => await _publisher.ValidateAsync(_repository, uploadPath));
    }

    [Test]
    public async Task ValidateAsync_RejectsAVersionOlderThanAnAnyBuildItWouldSupersede()
    {
        // Arrange
        var repository = GivenMultiArchitectureRepository();
        _packageArchitecture = Architectures.Any;
        _packageVersion = PackageFixtures.UpgradePackageVersion;
        await PublishAsync(repository.Id);
        _packageArchitecture = "aarch64";
        _packageVersion = PackageFixtures.MinimalPackageVersion;
        var uploadPath = GivenUpload(_fixtureBytes);

        // Act & Assert
        await Assert.ThrowsAsync<PackageNotNewerException>(async () => await _publisher.ValidateAsync(repository, uploadPath));
    }

    [Test]
    public async Task ValidateAsync_AcceptsANewerVersion()
    {
        // Arrange
        await PublishAsync();
        _packageVersion = PackageFixtures.UpgradePackageVersion;
        var uploadPath = GivenUpload(_fixtureBytes);

        // Act & Assert
        await _publisher.ValidateAsync(_repository, uploadPath);
    }

    [Test]
    public async Task ValidateAsync_NeverComparesWithABuildForAnotherSpecificArchitecture()
    {
        // foo 2.0 for aarch64 may be published beside foo 3.0 for x86_64: neither replaces the other.
        // Arrange
        var repository = GivenMultiArchitectureRepository();
        _packageVersion = PackageFixtures.UpgradePackageVersion;
        await PublishAsync(repository.Id);
        _packageArchitecture = "aarch64";
        _packageVersion = PackageFixtures.MinimalPackageVersion;
        var uploadPath = GivenUpload(_fixtureBytes);

        // Act & Assert
        await _publisher.ValidateAsync(repository, uploadPath);
    }

    #endregion

    #region Failure and compensation

    [Test]
    public async Task PublishAsync_RepoAddFailure_LeavesNoRowAndNoNewFile()
    {
        // Arrange
        GivenRepoAddFails(stdErr: "==> ERROR: could not read the package");

        // Act & Assert
        await Assert.ThrowsAsync<CliToolFailedException>(async () => await PublishAsync());

        var expectedPath = _pathResolver.GetPackageFilePath(_repository.Id, PackageFixtures.MinimalPackageFileName);
        Assert.Multiple(() =>
        {
            Assert.That(_dbContext.PacmanPackages.Any(), Is.False, "The commit was never reached.");
            Assert.That(File.Exists(expectedPath), Is.False, "The file just written is removed again.");
        });
    }

    [Test]
    public async Task PublishAsync_RepoAddFailure_OnAReplacement_LeavesThePreviousVersionInPlace()
    {
        // Arrange
        var first = PublishAsync().GetAwaiter().GetResult();
        var previousPath = _pathResolver.GetPackageFilePath(_repository.Id, first!.Package.FileName);
        _packageVersion = PackageFixtures.UpgradePackageVersion;
        _cliRunner.Invocations.Clear();
        GivenRepoAddFails(stdErr: "==> ERROR: could not read the package");

        // Act & Assert
        await Assert.ThrowsAsync<CliToolFailedException>(async () => await PublishAsync());

        var stored = _dbContext.PacmanPackages.Single();
        Assert.Multiple(() =>
        {
            Assert.That(stored.Version, Is.EqualTo(PackageFixtures.MinimalPackageVersion),
                "The row is unchanged, so it still names the previous file.");
            Assert.That(File.Exists(previousPath), Is.True, "And the previous file is still there for it to name.");
        });
    }

    [Test]
    public async Task PublishAsync_ALockFileFailure_IsReportedLikeEveryOtherToolFailure()
    {
        // The tools distinguish their reasons only in prose, and a package name may contain the
        // word 'lock', so reading a reason out of the message would be wrong often enough to
        // matter. Every failure means the same thing to the caller: nothing was published.
        // Arrange
        GivenRepoAddFails(stdErr: "==> ERROR: Failed to acquire lockfile: db.lck.");

        // Act & Assert
        var thrown = await Assert.ThrowsAsync<CliToolFailedException>(async () => await PublishAsync());
        Assert.Multiple(() =>
        {
            Assert.That(thrown!.Tool, Is.EqualTo("repo-add"));
            Assert.That(thrown.Diagnostics, Does.Contain("lockfile"),
                "The diagnostics travel with the exception, so the reason is not lost.");
            Assert.That(_dbContext.PacmanPackages.Any(), Is.False);
        });
    }

    [Test]
    public async Task PublishAsync_CommitFailureAfterRepoAdd_RunsTheCompensatingRepoRemove()
    {
        // The database file now advertises a package the rows do not know about, and nothing else
        // would ever notice, so publishing has to undo it explicitly.
        // Arrange
        _dbContext.FailNextCommit = true;

        // Act & Assert
        await Assert.ThrowsAsync<CommitFailedException>(async () => await PublishAsync());

        var expectedPath = _pathResolver.GetPackageFilePath(_repository.Id, PackageFixtures.MinimalPackageFileName);
        VerifyRepoRemove(PackageFixtures.MinimalPackageName, Times.Once());
        Assert.Multiple(() =>
        {
            Assert.That(_dbContext.PacmanPackages.Any(), Is.False);
            Assert.That(File.Exists(expectedPath), Is.False, "A new package's file goes with its entry.");
        });
    }

    [Test]
    public async Task PublishAsync_CommitFailureAfterRepoAdd_OnAReplacement_RestoresThePreviousFile()
    {
        // Arrange
        var first = PublishAsync().GetAwaiter().GetResult();
        var previousPath = _pathResolver.GetPackageFilePath(_repository.Id, first!.Package.FileName);
        _packageVersion = PackageFixtures.UpgradePackageVersion;
        _cliRunner.Invocations.Clear();
        _dbContext.FailNextCommit = true;

        // Act & Assert
        await Assert.ThrowsAsync<CommitFailedException>(async () => await PublishAsync());

        var stored = _dbContext.PacmanPackages.Single();
        var orphanPath = _pathResolver.GetPackageFilePath(_repository.Id, PackageFixtures.UpgradePackageFileName);
        Assert.Multiple(() =>
        {
            Assert.That(stored.Version, Is.EqualTo(PackageFixtures.MinimalPackageVersion),
                "The commit failed, so the row still describes the previous version.");
            Assert.That(File.Exists(previousPath), Is.True,
                "The previous file is not deleted until after the commit, precisely so this can restore it.");
            Assert.That(File.Exists(orphanPath), Is.False,
                "And the file the rolled back publish wrote is removed, rather than left for nothing to name.");
        });

        VerifyRepoRemove(PackageFixtures.MinimalPackageName, Times.Once());
        VerifyRepoAdd(previousPath, Times.Once());
    }

    [Test]
    public async Task PublishAsync_CommitCancelledAfterRepoAdd_StillCompensates()
    {
        // A client that disconnects mid-commit cancels the token the publish is running under, and
        // that is one of the ordinary ways to reach the compensation at all. Compensation that
        // reused the token would abandon itself at its first await, leaving the database file
        // advertising a package no row describes — exactly what it exists to prevent.
        // Arrange
        using var cancellation = new CancellationTokenSource();
        _dbContext.CancelOnCommit = cancellation;

        // Act & Assert
        await Assert.ThrowsAsync<OperationCanceledException>(
            async () => await PublishAsync(cancellationToken: cancellation.Token));

        var expectedPath = _pathResolver.GetPackageFilePath(_repository.Id, PackageFixtures.MinimalPackageFileName);
        _cliRunner.Verify(
            c => c.RunToolAsync(
                It.Is<ICliTool>(t => t is RepoRemove),
                It.IsAny<ICliOutputHandler>(),
                It.Is<CancellationToken>(t => !t.IsCancellationRequested)),
            Times.Once,
            "The compensating repo-remove runs, and not on the cancelled token.");

        Assert.Multiple(() =>
        {
            Assert.That(_dbContext.PacmanPackages.Any(), Is.False);
            Assert.That(File.Exists(expectedPath), Is.False);
        });
    }

    #endregion

    #region Helpers

    private Task<PublishedPackage> PublishAsync(
        byte[]? content = null,
        CancellationToken cancellationToken = default) =>
        PublishAsync(_repository.Id, content, cancellationToken);

    /// <summary>
    /// Writes <paramref name="content"/> to an upload in the temporary directory, measures it as a
    /// host receiving it would, and publishes it into the repository as tracked by the context.
    /// </summary>
    private async Task<PublishedPackage> PublishAsync(
        Guid repositoryId,
        byte[]? content = null,
        CancellationToken cancellationToken = default)
    {
        var bytes = content ?? _fixtureBytes;
        var repository = await _dbContext.PacmanRepositories.SingleAsync(r => r.Id == repositoryId, CancellationToken.None);

        _lastUploadPath = GivenUpload(bytes);

        var upload = new PackageUpload(
            _lastUploadPath,
            Convert.ToHexStringLower(SHA256.HashData(bytes)),
            Convert.ToHexStringLower(MD5.HashData(bytes)),
            bytes.Length);
        return await _publisher.PublishAsync(repository, _publishingUser, upload, cancellationToken);
    }

    /// <summary>
    /// Writes <paramref name="bytes"/> to a new upload in the temporary directory.
    /// </summary>
    /// <returns>The upload's path.</returns>
    private string GivenUpload(byte[] bytes)
    {
        var tmpDir = Path.Combine(_dataDir, "tmp");
        Directory.CreateDirectory(tmpDir);
        var path = Path.Combine(tmpDir, $"{Guid.NewGuid():N}.upload");
        File.WriteAllBytes(path, bytes);
        return path;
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
    /// A repository of the owner's supporting two architectures, which the entity allows even
    /// though the wire model does not yet.
    /// </summary>
    private PacmanRepository GivenMultiArchitectureRepository()
    {
        var repository = GivenRepository("multi", _owner, isPublic: false, [Architectures.X86_64, "aarch64"]);
        _dbContext.SaveChanges();
        return repository;
    }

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

    private void GivenRepoAddFails(string stdErr)
    {
        _cliRunner
            .Setup(c => c.RunToolAsync(It.IsAny<RepoAdd>(), It.IsAny<ICliOutputHandler>(),
                It.IsAny<CancellationToken>()))
            .Returns<ICliTool, ICliOutputHandler, CancellationToken>(async (tool, handler, _) =>
            {
                await WriteToolOutputAsync(tool, handler, stdErr);
                return 1;
            });
    }

    /// <summary>
    /// Feeds a tool's diagnostics through the handler the publisher passed in, the way the real runner
    /// would, so that the publisher sees the message it has to classify.
    /// </summary>
    private static async Task WriteToolOutputAsync(ICliTool tool, ICliOutputHandler handler, string stdErr)
    {
        using var stdOutReader = new StreamReader(new MemoryStream());
        using var stdErrReader = new StreamReader(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(stdErr)));
        await handler.HandleOutputAsync(tool, stdOutReader, stdErrReader);
    }

    private void VerifyRepoAdd(string packageFilePath, Times times) =>
        _cliRunner.Verify(
            c => c.RunToolAsync(
                It.Is<ICliTool>(t => t is RepoAdd && t.Arguments.Contains(packageFilePath)),
                It.IsAny<ICliOutputHandler>(),
                It.IsAny<CancellationToken>()),
            times);

    private void VerifyRepoAddInto(string architecture, string packageFilePath, Times times) =>
        _cliRunner.Verify(
            c => c.RunToolAsync(
                It.Is<ICliTool>(t => t is RepoAdd
                                     && t.WorkingDirectory.EndsWith($"/db/{architecture}")
                                     && t.Arguments.Contains(packageFilePath)),
                It.IsAny<ICliOutputHandler>(),
                It.IsAny<CancellationToken>()),
            times);

    private void VerifyRepoRemoveFrom(string architecture, string packageName, Times times, string? because = null) =>
        _cliRunner.Verify(
            c => c.RunToolAsync(
                It.Is<ICliTool>(t => t is RepoRemove
                                     && t.WorkingDirectory.EndsWith($"/db/{architecture}")
                                     && t.Arguments.Contains(packageName)),
                It.IsAny<ICliOutputHandler>(),
                It.IsAny<CancellationToken>()),
            times,
            because ?? string.Empty);

    private void VerifyRepoRemove(string packageName, Times times) =>
        _cliRunner.Verify(
            c => c.RunToolAsync(
                It.Is<ICliTool>(t => t is RepoRemove && t.Arguments.Contains(packageName)),
                It.IsAny<ICliOutputHandler>(),
                It.IsAny<CancellationToken>()),
            times);

    private void VerifyNoDatabaseToolRan() =>
        _cliRunner.Verify(
            c => c.RunToolAsync(It.IsAny<ICliTool>(), It.IsAny<ICliOutputHandler>(), It.IsAny<CancellationToken>()),
            Times.Never);

    /// <summary>
    /// The failure the compensation cases need, and the one that is otherwise unreachable: a commit
    /// that fails after the side effects have already happened.
    /// </summary>
    private sealed class CommitFailedException() : Exception("The commit failed, as this test asked it to.");

    /// <summary>
    /// A context whose asynchronous commit can be made to fail once, so that a test can reach the
    /// window between a successful <c>repo-add</c> and a persisted row.
    /// </summary>
    private sealed class FailingCommitDbContext(DbContextOptions<PacmanManagerDbContext> options)
        : PacmanManagerDbContext(options)
    {
        public bool FailNextCommit { get; set; }

        /// <summary>
        /// Cancelled as the commit fails, which is what a client disconnecting mid-commit does to
        /// the token the publish is running under.
        /// </summary>
        public CancellationTokenSource? CancelOnCommit { get; set; }

        public override Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            if (CancelOnCommit is not null)
            {
                CancelOnCommit.Cancel();
                throw new OperationCanceledException(CancelOnCommit.Token);
            }

            if (FailNextCommit)
            {
                FailNextCommit = false;
                throw new CommitFailedException();
            }

            return base.SaveChangesAsync(cancellationToken);
        }
    }

    #endregion
}
