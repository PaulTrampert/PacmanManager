using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using PacmanManager.Entities;
using PacmanManager.RepoHost.Models;
using PacmanManager.TestUtils;
using static PacmanManager.RepoHost.Test.PackagePublishing;
using Job = PacmanManager.RepoHost.Models.Job;

namespace PacmanManager.RepoHost.Test;

/// <summary>
/// End-to-end tests for publishing and deleting a package. These run the application in a Docker
/// container, so the package is uploaded over real HTTP, read by real libalpm, added by the real
/// <c>repo-add</c> and removed by the real <c>repo-remove</c>.
/// </summary>
/// <remarks>
/// A publish is validated on the request and carried out by the Worker, so a test that checks what
/// a publish did waits for its job to finish first.
/// </remarks>
[TestFixture]
public class PackagePublishingTests
{
    private EndToEndTestFixture _fixture = null!;
    private HttpClient _client = null!;
    private HttpClient _otherUsersClient = null!;

    private byte[] _packageBytes = null!;
    private byte[] _upgradeBytes = null!;
    private string _expectedSha256 = null!;

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        _fixture = new EndToEndTestFixture();
        await _fixture.StartAsync();

        _client = _fixture.HttpClient;
        _client.DefaultRequestHeaders.Authorization = await BearerFor(_fixture.AuthContainer!.DefaultCredentials);

        _otherUsersClient = new HttpClient { BaseAddress = new Uri(_fixture.BaseUrl) };
        _otherUsersClient.DefaultRequestHeaders.Authorization =
            await BearerFor(_fixture.AuthContainer.SecondaryCredentials);

        _packageBytes = await File.ReadAllBytesAsync(PackageFixtures.MinimalPackagePath);
        _upgradeBytes = await File.ReadAllBytesAsync(PackageFixtures.UpgradePackagePath);
        _expectedSha256 = Convert.ToHexStringLower(SHA256.HashData(_packageBytes));
    }

    [OneTimeTearDown]
    public async Task OneTimeTearDown()
    {
        _otherUsersClient.Dispose();
        await _fixture.DisposeAsync();
    }

    #region Publishing

    [Test]
    public async Task Publish_ReturnsAcceptedWithAPendingJobNamingTheRepository()
    {
        // Arrange
        var repository = await GivenRepositoryAsync("publish-accepted");

        // Act
        var response = await PostPackageAsync(_client, repository.Id, _packageBytes);
        var job = await ReadJobAsync(response);

        // Assert
        Assert.Multiple(() =>
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Accepted));
            Assert.That(job.State, Is.EqualTo(JobState.Pending));
            Assert.That(job.AffectedEntities, Is.EqualTo(new[]
            {
                new AffectedEntity { Type = JobEntityType.Repository, Id = repository.Id },
            }));
            Assert.That(response.Headers.Location, Is.Not.Null);
            Assert.That(PathOf(response.Headers.Location!), Is.EqualTo($"/api/v1/Jobs/{job.Id}"),
                "The Location is the job's own route.");
        });

        // Not left running into the next test.
        await WaitForJobAsync(_client, job.Id);
    }

    [Test]
    public async Task Publish_TheAcceptedJobIsTheOneItsLocationShows()
    {
        // Arrange
        var repository = await GivenRepositoryAsync("publish-location");
        var response = await PostPackageAsync(_client, repository.Id, _packageBytes);
        var accepted = await ReadJobAsync(response);

        // Act
        var shown = await _client.GetFromJsonAsync<Job>(response.Headers.Location, JsonOptions);

        // Assert
        Assert.Multiple(() =>
        {
            Assert.That(shown!.Id, Is.EqualTo(accepted.Id));
            Assert.That(shown.CreatedAt, Is.EqualTo(accepted.CreatedAt).Within(TimeSpan.FromMilliseconds(1)));
        });
        await WaitForJobAsync(_client, accepted.Id);
    }

    [Test]
    public async Task Publish_TheJobCompletesNamingTheRepositoryAndThePublishedPackage()
    {
        // Arrange
        var repository = await GivenRepositoryAsync("publish-completes");

        // Act
        var job = await PublishAndWaitAsync(_client, repository.Id, _packageBytes);

        // Assert
        Assert.That(job.State, Is.EqualTo(JobState.Completed), job.Error);
        var packageId = job.AffectedEntities.Single(e => e.Type == JobEntityType.Package).Id;
        var package = await _client.GetFromJsonAsync<Package>($"/api/v1/packages/{packageId}", JsonOptions);
        Assert.Multiple(() =>
        {
            Assert.That(job.AffectedEntities.Select(e => e.Type),
                Is.EquivalentTo(new[] { JobEntityType.Repository, JobEntityType.Package }));
            Assert.That(job.AffectedEntities.Single(e => e.Type == JobEntityType.Repository).Id,
                Is.EqualTo(repository.Id));
            Assert.That(package!.Name, Is.EqualTo(PackageFixtures.MinimalPackageName));
            Assert.That(package.Version, Is.EqualTo(PackageFixtures.MinimalPackageVersion));
            Assert.That(package.Architecture, Is.EqualTo(PackageFixtures.MinimalPackageArchitecture));
            Assert.That(package.FileName, Is.EqualTo(PackageFixtures.MinimalPackageFileName));
            Assert.That(package.RepositoryId, Is.EqualTo(repository.Id));
            Assert.That(package.CompressedSize, Is.EqualTo(_packageBytes.Length));
        });
    }

    [Test]
    public async Task Publish_TheCompletedJobLeavesNoUploadBehind()
    {
        // Arrange
        var repository = await GivenRepositoryAsync("publish-upload-deleted");
        var uploadsBefore = await ListUploadsAsync();

        // Act
        await PublishPackageAsync(_client, repository.Id, _packageBytes);

        // Assert
        Assert.That(await ListUploadsAsync(), Is.EquivalentTo(uploadsBefore),
            "The Worker deletes the upload once it has published it.");
    }

    [Test]
    public async Task Publish_ReadsEveryFieldOutOfTheUploadedFile()
    {
        // Nothing here was asserted by the caller: the request body was the package and nothing
        // else.
        // Arrange
        var repository = await GivenRepositoryAsync("publish-metadata");

        // Act
        var package = await PublishPackageAsync(_client, repository.Id, _packageBytes);

        // Assert
        Assert.Multiple(() =>
        {
            Assert.That(package.Description, Is.EqualTo(PackageFixtures.MinimalPackageDescription));
            Assert.That(package.Base, Is.EqualTo(PackageFixtures.MinimalPackageBase));
            Assert.That(package.Url, Is.EqualTo(PackageFixtures.MinimalPackageUrl));
            Assert.That(package.Packager, Is.EqualTo(PackageFixtures.MinimalPackagePackager));
            Assert.That(package.InstalledSize, Is.EqualTo(PackageFixtures.MinimalPackageInstalledSize));
            Assert.That(package.BuildDate.ToUnixTimeSeconds(),
                Is.EqualTo(PackageFixtures.MinimalPackageBuildDateUnixSeconds));
            Assert.That(package.Licenses, Is.EqualTo(new[] { PackageFixtures.MinimalPackageLicense }));
            Assert.That(package.Groups, Is.EqualTo(new[] { PackageFixtures.MinimalPackageGroup }));
            Assert.That(package.Depends, Is.EqualTo(new[] { PackageFixtures.MinimalPackageDepend }));
            Assert.That(package.OptDepends, Is.EqualTo(new[] { PackageFixtures.MinimalPackageOptDepend }));
            Assert.That(package.MakeDepends, Is.EqualTo(new[] { PackageFixtures.MinimalPackageMakeDepend }));
            Assert.That(package.CheckDepends, Is.EqualTo(new[] { PackageFixtures.MinimalPackageCheckDepend }));
            Assert.That(package.Provides, Is.EqualTo(new[] { PackageFixtures.MinimalPackageProvides }));
            Assert.That(package.Conflicts, Is.EqualTo(new[] { PackageFixtures.MinimalPackageConflict }));
            Assert.That(package.Replaces, Is.EqualTo(new[] { PackageFixtures.MinimalPackageReplaces }));
        });
    }

    [Test]
    public async Task Publish_StoresChecksumsThatAgreeWithTheBytesAndWithRepoAdd()
    {
        // The API and the database a pacman client reads have to say the same thing about the same
        // file, which is why the SHA-256 is computed over the upload rather than read back from
        // libalpm — for a file-loaded package libalpm reports null.
        // Arrange
        var repository = await GivenRepositoryAsync("publish-checksums");

        // Act
        var package = await PublishPackageAsync(_client, repository.Id, _packageBytes);
        var databaseEntry = await ReadRepositoryDatabaseAsync(repository.Id);

        // Assert
        Assert.Multiple(() =>
        {
            Assert.That(package.Sha256Sum, Is.EqualTo(_expectedSha256), "The API's checksum is of the bytes sent.");
            Assert.That(FieldOf(databaseEntry, "%SHA256SUM%"), Is.EqualTo(_expectedSha256),
                "And repo-add recorded the same one for the same file.");
            Assert.That(FieldOf(databaseEntry, "%FILENAME%"), Is.EqualTo(package.FileName));

            // There is deliberately no %MD5SUM% assertion: pacman 7's repo-add records only
            // %SHA256SUM%, so the database has nothing to compare against, and the API does not
            // publish the stored MD5. The MD5 of the uploaded bytes is asserted against the row
            // itself in PackagePublisherPublishTests.
        });
    }

    [Test]
    public async Task Publish_AddsThePackageToTheRepositoryDatabase()
    {
        // Arrange
        var repository = await GivenRepositoryAsync("publish-repo-add");

        // Act
        await PublishPackageAsync(_client, repository.Id, _packageBytes);
        var databaseEntry = await ReadRepositoryDatabaseAsync(repository.Id);

        // Assert
        Assert.Multiple(() =>
        {
            Assert.That(FieldOf(databaseEntry, "%NAME%"), Is.EqualTo(PackageFixtures.MinimalPackageName));
            Assert.That(FieldOf(databaseEntry, "%VERSION%"), Is.EqualTo(PackageFixtures.MinimalPackageVersion));
        });
    }

    [Test]
    public async Task Publish_ANewerVersion_ReplacesThePackageAndKeepsTheIdentity()
    {
        // A repository holds exactly one version of a package, so replacing one is the normal path.
        // Arrange
        var repository = await GivenRepositoryAsync("publish-replace");
        var first = await PublishPackageAsync(_client, repository.Id, _packageBytes);

        // Act
        var second = await PublishPackageAsync(_client, repository.Id, _upgradeBytes);

        // Assert
        Assert.Multiple(() =>
        {
            Assert.That(second.Id, Is.EqualTo(first.Id), "The completed job names the same package.");
            Assert.That(second.Version, Is.EqualTo(PackageFixtures.UpgradePackageVersion));
            Assert.That(second.CreatedAt, Is.EqualTo(first.CreatedAt).Within(TimeSpan.FromMicroseconds(1)));
            Assert.That(second.UpdatedAt, Is.GreaterThan(first.CreatedAt));
        });
    }

    [Test]
    public async Task Publish_ANewerVersion_LeavesOnlyTheNewOneInTheRepositoryDatabase()
    {
        // What a pacman client syncs has to agree with what the API reports, so the superseded
        // entry goes when the row does.
        // Arrange
        var repository = await GivenRepositoryAsync("publish-replace-database");
        await PublishPackageAsync(_client, repository.Id, _packageBytes);

        // Act
        await PublishPackageAsync(_client, repository.Id, _upgradeBytes);

        // Assert
        var databaseEntry = await ReadRepositoryDatabaseAsync(repository.Id);
        Assert.Multiple(() =>
        {
            Assert.That(FieldOf(databaseEntry, "%VERSION%"), Is.EqualTo(PackageFixtures.UpgradePackageVersion));
            Assert.That(databaseEntry, Does.Not.Contain(PackageFixtures.MinimalPackageVersion),
                "The superseded version is gone from the database a client would sync.");
        });
    }

    #endregion

    #region Rejected uploads

    [Test]
    public async Task Publish_AFileThatIsNotAPackage_ReturnsBadRequest_BeforeAJobExists()
    {
        // Arrange
        var repository = await GivenRepositoryAsync("publish-not-a-package");
        var uploadsBefore = await ListUploadsAsync();

        // Act
        var response = await PostPackageAsync(_client, repository.Id, "this is not a package"u8.ToArray());

        // Assert
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        await AssertNothingScheduledAsync(_client, repository.Id, uploadsBefore);
    }

    [Test]
    public async Task Publish_APackageForAnArchitectureTheRepositoryDoesNotServe_ReturnsBadRequest_BeforeAJobExists()
    {
        // The wire model only lets a repository support x86_64 today, so the repository is moved to
        // another architecture in the database.
        // Arrange
        var repository = await GivenRepositoryAsync("publish-wrong-architecture");
        await using (var db = _fixture.CreateDbContext())
        {
            var stored = await db.PacmanRepositories.SingleAsync(r => r.Id == repository.Id);
            stored.SupportedArchitectures = ["aarch64"];
            await db.SaveChangesAsync();
        }

        var uploadsBefore = await ListUploadsAsync();

        // Act
        var response = await PostPackageAsync(_client, repository.Id, _packageBytes);

        // Assert
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest),
            await response.Content.ReadAsStringAsync());
        await AssertNothingScheduledAsync(_client, repository.Id, uploadsBefore);
    }

    [Test]
    public async Task Publish_TheVersionAlreadyPublished_ReturnsConflict_BeforeAJobExists()
    {
        // Pacman rolls forward and never back, and the bytes of a published version are bytes a
        // client may already have cached against the checksum it synced, so the second push of a
        // version is refused rather than overwriting it.
        // Arrange
        var repository = await GivenRepositoryAsync("publish-same-version");
        await PublishPackageAsync(_client, repository.Id, _packageBytes);
        var jobsBefore = await JobsNamingAsync(_client, repository.Id);
        var uploadsBefore = await ListUploadsAsync();

        // Act
        var response = await PostPackageAsync(_client, repository.Id, _packageBytes);

        // Assert
        var stored = await _client.GetFromJsonAsync<Package>(
            $"/api/v1/repositories/{repository.Id}/packages/{PackageFixtures.MinimalPackageName}", JsonOptions);
        var jobsAfter = await JobsNamingAsync(_client, repository.Id);
        var uploadsAfter = await ListUploadsAsync();

        Assert.Multiple(() =>
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Conflict));
            Assert.That(jobsAfter, Is.EquivalentTo(jobsBefore), "No job is created for the refused upload.");
            Assert.That(uploadsAfter, Is.EquivalentTo(uploadsBefore), "Nor is its upload kept.");
            Assert.That(stored!.Version, Is.EqualTo(PackageFixtures.MinimalPackageVersion),
                "The published package is left exactly as it was.");
            Assert.That(stored.Sha256Sum, Is.EqualTo(_expectedSha256));
        });
    }

    [Test]
    public async Task Publish_AnOlderVersionThanTheOnePublished_ReturnsConflict()
    {
        // Arrange
        var repository = await GivenRepositoryAsync("publish-older-version");
        await PublishPackageAsync(_client, repository.Id, _upgradeBytes);

        // Act
        var response = await PostPackageAsync(_client, repository.Id, _packageBytes);

        // Assert
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Conflict));
    }

    [Test]
    public async Task Publish_APackageOverTheConfiguredCeiling_ReturnsPayloadTooLarge()
    {
        // The limit is a configurable maximum rather than no limit at all, so that too large a
        // package is a 413 that names a limit and not an out of disk.
        // Arrange
        var repository = await GivenRepositoryAsync("publish-too-large");
        var oversized = new byte[EndToEndTestFixture.MaxUploadBytes + 1];
        var uploadsBefore = await ListUploadsAsync();

        // Its own client, because refusing the body without draining it costs the connection, and a
        // pooled one would take the next test's request down with it.
        using var client = new HttpClient { BaseAddress = new Uri(_fixture.BaseUrl) };
        client.DefaultRequestHeaders.Authorization = _client.DefaultRequestHeaders.Authorization;

        // Act
        var response = await PostPackageAsync(client, repository.Id, oversized);

        // Assert
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.RequestEntityTooLarge));
        await AssertNothingScheduledAsync(_client, repository.Id, uploadsBefore);
    }

    #endregion

    #region Authorization

    [Test]
    public async Task Publish_WithoutAuthentication_ReturnsUnauthorized_AndLeavesNoUploadOrJob()
    {
        // Arrange
        var repository = await GivenRepositoryAsync("publish-anonymous", isPublic: true);
        using var anonymous = new HttpClient { BaseAddress = new Uri(_fixture.BaseUrl) };
        var uploadsBefore = await ListUploadsAsync();

        // Act
        var response = await PostPackageAsync(anonymous, repository.Id, _packageBytes);

        // Assert
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        await AssertNothingScheduledAsync(_client, repository.Id, uploadsBefore);
    }

    [Test]
    public async Task Publish_ToSomebodyElsesPublicRepository_ReturnsForbidden_AndLeavesNoUploadOrJob()
    {
        // The repository is public, so its existence is already known and refusing the publish
        // leaks nothing.
        // Arrange
        var repository = await GivenRepositoryAsync("publish-theirs-public", isPublic: true,
            client: _otherUsersClient);
        var uploadsBefore = await ListUploadsAsync();

        // Act
        var response = await PostPackageAsync(_client, repository.Id, _packageBytes);

        // Assert
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
        await AssertNothingScheduledAsync(_client, repository.Id, uploadsBefore);
    }

    [Test]
    public async Task Publish_ToSomebodyElsesPrivateRepository_ReturnsNotFound_AndLeavesNoUploadOrJob()
    {
        // A private repository has to stay indistinguishable from one that is not there.
        // Arrange
        var repository = await GivenRepositoryAsync("publish-theirs-private", isPublic: false,
            client: _otherUsersClient);
        var uploadsBefore = await ListUploadsAsync();

        // Act
        var response = await PostPackageAsync(_client, repository.Id, _packageBytes);

        // Assert
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        await AssertNothingScheduledAsync(_client, repository.Id, uploadsBefore);
    }

    [Test]
    public async Task Publish_ToARepositoryThatDoesNotExist_ReturnsNotFound_AndLeavesNoUploadOrJob()
    {
        // Arrange
        var repositoryId = Guid.NewGuid();
        var uploadsBefore = await ListUploadsAsync();

        // Act
        var response = await PostPackageAsync(_client, repositoryId, _packageBytes);

        // Assert
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        await AssertNothingScheduledAsync(_client, repositoryId, uploadsBefore);
    }

    #endregion

    #region Deleting

    [Test]
    public async Task Delete_APublishedPackage_ReturnsNoContentAndTakesItOutOfTheListing()
    {
        // Arrange
        var repository = await GivenRepositoryAsync("delete-by-id");
        var package = await PublishPackageAsync(_client, repository.Id, _packageBytes);

        // Act
        var response = await _client.DeleteAsync($"/api/v1/packages/{package.Id}");

        // Assert
        var listing = await _client.GetFromJsonAsync<PaginatedResponse<Package, PackageSortField>>(
            $"/api/v1/repositories/{repository.Id}/packages");
        var read = await _client.GetAsync($"/api/v1/packages/{package.Id}");

        Assert.Multiple(() =>
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.NoContent));
            Assert.That(listing!.Total, Is.Zero, "It is gone from the listing.");
            Assert.That(read.StatusCode, Is.EqualTo(HttpStatusCode.NotFound), "And from the read route.");
        });
    }

    [Test]
    public async Task Delete_APublishedPackage_TakesItOutOfTheRepositoryDatabaseAndOffDisk()
    {
        // What a pacman client syncs has to agree with what the API reports, so the entry goes when
        // the row does — and the file goes last, once nothing names it.
        // Arrange
        var repository = await GivenRepositoryAsync("delete-repo-remove");
        var package = await PublishPackageAsync(_client, repository.Id, _packageBytes);

        // Act
        await _client.DeleteAsync($"/api/v1/packages/{package.Id}");

        // Assert
        var databaseEntries = await ReadRepositoryDatabaseAsync(repository.Id);
        var storedFiles = await _fixture.ExecInApiContainerAsync(
            "sh", "-c", $"ls /data/repositories/{repository.Id} 2>/dev/null || true");

        Assert.Multiple(() =>
        {
            Assert.That(databaseEntries, Does.Not.Contain(PackageFixtures.MinimalPackageName),
                "repo-remove dropped the entry from the database a client would sync.");
            Assert.That(storedFiles, Does.Not.Contain(package.FileName),
                "And the file nothing names any more is gone too.");
        });
    }

    [Test]
    public async Task Delete_ByNaturalKey_DeletesTheSamePackageTheIdFormWould()
    {
        // The alias is what a build script knows: it has just published 'minimal-package' and has
        // never seen a package id.
        // Arrange
        var repository = await GivenRepositoryAsync("delete-by-name");
        await PublishPackageAsync(_client, repository.Id, _packageBytes);

        // Act
        var response = await _client.DeleteAsync(
            $"/api/v1/repositories/{repository.Id}/packages/{PackageFixtures.MinimalPackageName}");

        // Assert
        var listing = await _client.GetFromJsonAsync<PaginatedResponse<Package, PackageSortField>>(
            $"/api/v1/repositories/{repository.Id}/packages");

        Assert.Multiple(() =>
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.NoContent));
            Assert.That(listing!.Total, Is.Zero);
        });
    }

    [Test]
    public async Task Delete_APackageThatWasAlreadyDeleted_ReturnsNotFound()
    {
        // Arrange
        var repository = await GivenRepositoryAsync("delete-twice");
        var package = await PublishPackageAsync(_client, repository.Id, _packageBytes);
        await _client.DeleteAsync($"/api/v1/packages/{package.Id}");

        // Act
        var response = await _client.DeleteAsync($"/api/v1/packages/{package.Id}");

        // Assert
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.NotFound),
            "A repeated delete is indistinguishable from a first one that found nothing.");
    }

    [Test]
    public async Task Delete_AndRepublish_PutsThePackageBack()
    {
        // Deleting takes the entry out of the database rather than leaving a tombstone, so the same
        // version can be published again afterwards.
        // Arrange
        var repository = await GivenRepositoryAsync("delete-then-republish");
        var package = await PublishPackageAsync(_client, repository.Id, _packageBytes);
        await _client.DeleteAsync($"/api/v1/packages/{package.Id}");

        // Act
        var republished = await PublishPackageAsync(_client, repository.Id, _packageBytes);

        // Assert
        var read = await _client.GetAsync($"/api/v1/packages/{republished.Id}");
        Assert.Multiple(() =>
        {
            Assert.That(read.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(republished.Id, Is.Not.EqualTo(package.Id),
                "Nothing is left of the deleted package to make this a replacement.");
        });
    }

    [Test]
    public async Task Delete_WithoutAuthentication_ReturnsUnauthorized()
    {
        // Arrange
        var repository = await GivenRepositoryAsync("delete-anonymous", isPublic: true);
        var package = await PublishPackageAsync(_client, repository.Id, _packageBytes);
        using var anonymous = new HttpClient { BaseAddress = new Uri(_fixture.BaseUrl) };

        // Act
        var response = await anonymous.DeleteAsync($"/api/v1/packages/{package.Id}");

        // Assert
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
    }

    [Test]
    public async Task Delete_FromSomebodyElsesPublicRepository_ReturnsForbidden()
    {
        // The repository is public, so its existence is already known and refusing the delete leaks
        // nothing.
        // Arrange
        var repository = await GivenRepositoryAsync("delete-theirs-public", isPublic: true,
            client: _otherUsersClient);
        var package = await PublishPackageAsync(_otherUsersClient, repository.Id, _packageBytes);

        // Act
        var response = await _client.DeleteAsync($"/api/v1/packages/{package.Id}");

        // Assert
        var stillThere = await _otherUsersClient.GetAsync($"/api/v1/packages/{package.Id}");
        Assert.Multiple(() =>
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
            Assert.That(stillThere.StatusCode, Is.EqualTo(HttpStatusCode.OK), "Nothing was deleted.");
        });
    }

    [Test]
    public async Task Delete_FromSomebodyElsesPrivateRepository_ReturnsNotFound()
    {
        // A private repository has to stay indistinguishable from one that is not there.
        // Arrange
        var repository = await GivenRepositoryAsync("delete-theirs-private", isPublic: false,
            client: _otherUsersClient);
        var package = await PublishPackageAsync(_otherUsersClient, repository.Id, _packageBytes);

        // Act
        var response = await _client.DeleteAsync($"/api/v1/packages/{package.Id}");

        // Assert
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
    }

    #endregion

    #region Deleting the repository

    [Test]
    public async Task DeleteRepository_RemovesTheRepositorysDirectory_PackagesAndEveryDatabaseFileWithIt()
    {
        // Everything a repository owns on disk is under one directory: the package files, and every
        // file repo-add writes for each architecture. Deleting the repository deletes that
        // directory, so nothing it wrote is left behind.
        // Arrange
        var repository = await GivenRepositoryAsync("delete-whole-repository");
        var package = await PublishPackageAsync(_client, repository.Id, _packageBytes);
        var directory = $"/data/repositories/{repository.Id}";
        var databaseDirectory = $"{directory}/db/{PackageFixtures.MinimalPackageArchitecture}";

        var before = await _fixture.ExecInApiContainerAsync("sh", "-c", $"ls -A {directory} {databaseDirectory}");
        Assert.That(before, Does.Contain(package.FileName).And.Contain($"{repository.Id}.files.tar.gz"),
            "The repository's directory holds the package and the whole repo-add file set before the delete.");

        // Act
        var response = await _client.DeleteAsync($"/api/v1/repositories/{repository.Id}");

        // Assert
        var after = await _fixture.ExecInApiContainerAsync(
            "sh", "-c", $"if [ -e {directory} ]; then echo present; else echo absent; fi");

        Assert.Multiple(() =>
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.NoContent));
            Assert.That(after.Trim(), Is.EqualTo("absent"));
        });
    }

    #endregion

    #region Helpers

    private async Task<AuthenticationHeaderValue> BearerFor(Containers.KeycloakCredentials credentials) =>
        new("Bearer", await _fixture.AuthContainer!.GetBearerTokenAsync(credentials));

    private async Task<Repository> GivenRepositoryAsync(
        string name,
        bool isPublic = false,
        HttpClient? client = null)
    {
        var response = await (client ?? _client).PostAsJsonAsync("/api/v1/repositories", new WriteRepositoryRequest
        {
            Name = name,
            IsPublic = isPublic,
        });

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Created),
            $"Arranging '{name}' failed: {await response.Content.ReadAsStringAsync()}");

        return (await response.Content.ReadFromJsonAsync<Repository>())!;
    }

    /// <summary>
    /// The path of a <c>Location</c>, whether the API wrote it absolute or relative.
    /// </summary>
    private static string PathOf(Uri location) => location.IsAbsoluteUri ? location.AbsolutePath : location.OriginalString;

    /// <summary>
    /// The files waiting in the upload directory the API and the Worker share.
    /// </summary>
    private async Task<IReadOnlyList<string>> ListUploadsAsync()
    {
        var listing = await _fixture.ExecInApiContainerAsync(
            "sh", "-c", "ls -A /data/tmp/package-uploads 2>/dev/null || true");
        return listing.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    /// <summary>
    /// The ids of the jobs <paramref name="client"/>'s user scheduled that name
    /// <paramref name="repositoryId"/>.
    /// </summary>
    private static async Task<IReadOnlyList<Guid>> JobsNamingAsync(HttpClient client, Guid repositoryId)
    {
        var page = await client.GetFromJsonAsync<PaginatedResponse<Job, JobSortField>>(
            "/api/v1/Jobs?pageSize=500", JsonOptions);
        return page!.Results
            .Where(j => j.AffectedEntities.Any(e => e.Type == JobEntityType.Repository && e.Id == repositoryId))
            .Select(j => j.Id)
            .ToList();
    }

    /// <summary>
    /// Asserts that a refused publish to <paramref name="repositoryId"/> created no job for
    /// <paramref name="client"/>'s user, nor for the other user, and left no upload behind.
    /// </summary>
    private async Task AssertNothingScheduledAsync(HttpClient client, Guid repositoryId,
        IReadOnlyList<string> uploadsBefore)
    {
        var jobs = await JobsNamingAsync(client, repositoryId);
        var othersJobs = await JobsNamingAsync(_otherUsersClient, repositoryId);
        var uploads = await ListUploadsAsync();
        Assert.Multiple(() =>
        {
            Assert.That(jobs, Is.Empty, "No job is created.");
            Assert.That(othersJobs, Is.Empty, "Not for anybody.");
            Assert.That(uploads, Is.EquivalentTo(uploadsBefore), "No upload is left behind.");
        });
    }

    /// <summary>
    /// Reads the <c>desc</c> entries out of a repository's <c>x86_64</c> <c>.db.tar.gz</c>, which is
    /// what <c>repo-add</c> wrote and what a pacman client would sync.
    /// </summary>
    private Task<string> ReadRepositoryDatabaseAsync(Guid repositoryId) =>
        _fixture.ExecInApiContainerAsync(
            "tar", "-xOzf",
            $"/data/repositories/{repositoryId}/db/{PackageFixtures.MinimalPackageArchitecture}/{repositoryId}.db.tar.gz");

    /// <summary>
    /// Pulls one field out of a pacman database entry, whose format is a <c>%KEY%</c> line followed
    /// by the value on the next line.
    /// </summary>
    private static string? FieldOf(string entry, string key)
    {
        var lines = entry.Split('\n').Select(l => l.TrimEnd('\r')).ToArray();
        var keyIndex = Array.IndexOf(lines, key);
        return keyIndex >= 0 && keyIndex + 1 < lines.Length ? lines[keyIndex + 1] : null;
    }

    #endregion
}
