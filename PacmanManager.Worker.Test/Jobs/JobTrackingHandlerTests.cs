using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using PacmanManager.Commands;
using PacmanManager.Entities;
using PacmanManager.Worker.Jobs;
using Wolverine;

namespace PacmanManager.Worker.Test.Jobs;

public class JobTrackingHandlerTests
{
    private DbContextOptions<PacmanManagerDbContext> _dbOptions = null!;
    private PacmanManagerDbContext _db = null!;
    private TestJobBehaviour _behaviour = null!;
    private TestCommandJobHandler _handler = null!;

    [SetUp]
    public void SetUp()
    {
        _dbOptions = new DbContextOptionsBuilder<PacmanManagerDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        _db = new PacmanManagerDbContext(_dbOptions);
        _behaviour = new TestJobBehaviour();
        _handler = new TestCommandJobHandler(_db, NullLogger<TestCommandJobHandler>.Instance, _behaviour);
    }

    [TearDown]
    public void TearDown() => _db.Dispose();

    private async Task<Job> SeedJobAsync(Job job)
    {
        await using var db = new PacmanManagerDbContext(_dbOptions);
        db.Jobs.Add(job);
        await db.SaveChangesAsync();
        return job;
    }

    private Task<Job> SeedJobAsync(string value = "stored") =>
        SeedJobAsync(Job.For(new TestCommand(value), null));

    private async Task<Job> ReloadAsync(Guid id)
    {
        await using var db = new PacmanManagerDbContext(_dbOptions);
        return await db.Jobs.Include(j => j.AffectedEntities).AsNoTracking().SingleAsync(j => j.Id == id);
    }

    private static Envelope EnvelopeFor(Guid? jobId, int attempt = 1, string value = "wire")
    {
        var envelope = new Envelope(new TestCommand(value)) { Attempts = attempt };
        if (jobId is not null)
        {
            envelope.Headers[JobEnvelopeHeaders.JobId] = jobId.ToString();
        }

        return envelope;
    }

    private Task HandleAsync(Envelope envelope) =>
        _handler.HandleAsync((TestCommand)envelope.Message!, envelope, CancellationToken.None);

    [Test]
    public async Task HandleAsync_RunsTheJobsStoredMessage_NotTheWireCopy()
    {
        var job = await SeedJobAsync("stored");

        await HandleAsync(EnvelopeFor(job.Id, value: "wire"));

        Assert.That(_behaviour.Runs, Has.Count.EqualTo(1));
        Assert.That(_behaviour.Runs[0].Id, Is.EqualTo(job.Id));
        Assert.That(_behaviour.Runs[0].Message, Is.EqualTo(new TestCommand("stored")));
    }

    [Test]
    public async Task HandleAsync_MarksTheJobRunningWhileItRuns()
    {
        var job = await SeedJobAsync();
        JobState? stateWhileRunning = null;
        _behaviour.Run = async _ =>
        {
            stateWhileRunning = (await ReloadAsync(job.Id)).State;
            return [];
        };

        await HandleAsync(EnvelopeFor(job.Id));

        Assert.That(stateWhileRunning, Is.EqualTo(JobState.Running));
    }

    [Test]
    public async Task HandleAsync_WhenTheInnerHandlerReturns_CompletesTheJob()
    {
        var job = await SeedJobAsync();

        await HandleAsync(EnvelopeFor(job.Id));

        var stored = await ReloadAsync(job.Id);
        Assert.That(stored.State, Is.EqualTo(JobState.Completed));
        Assert.That(stored.Error, Is.Null);
    }

    [Test]
    public async Task HandleAsync_WhenTheInnerHandlerReturns_AddsTheAffectedEntitiesItReturned()
    {
        var repositoryId = Guid.NewGuid();
        var packageId = Guid.NewGuid();
        var job = Job.For(new TestCommand("stored"), null);
        job.AffectedEntities.Add(new JobAffectedEntity
            { JobId = job.Id, EntityType = JobEntityType.Repository, EntityId = repositoryId });
        await SeedJobAsync(job);
        _behaviour.Run = _ => Task.FromResult<IEnumerable<AffectedEntity>>(
        [
            new AffectedEntity(JobEntityType.Package, packageId),
            new AffectedEntity(JobEntityType.Package, packageId),
            new AffectedEntity(JobEntityType.Repository, repositoryId),
        ]);

        await HandleAsync(EnvelopeFor(job.Id));

        var stored = await ReloadAsync(job.Id);
        Assert.That(stored.AffectedEntities.Select(e => (e.EntityType, e.EntityId)), Is.EquivalentTo(new[]
        {
            (JobEntityType.Repository, repositoryId),
            (JobEntityType.Package, packageId),
        }));
    }

    [Test]
    public async Task HandleAsync_WhenTheInnerHandlerRejects_FailsTheJobWithTheRejectionAndRethrows()
    {
        var job = await SeedJobAsync();
        _behaviour.Run = _ => throw new JobRejectedException("Repository no longer exists.");

        await Assert.ThrowsAsync<JobRejectedException>(() => HandleAsync(EnvelopeFor(job.Id, attempt: 1)));

        var stored = await ReloadAsync(job.Id);
        Assert.That(stored.State, Is.EqualTo(JobState.Failed));
        Assert.That(stored.Error, Is.EqualTo("Repository no longer exists."));
    }

    [Test]
    public async Task HandleAsync_WhenTheInnerHandlerFailsOnTheLastAttemptWithARetryLeft_LeavesTheJobPending()
    {
        var job = await SeedJobAsync();
        _behaviour.Run = _ => throw new IOException("repo-add could not take its lock.");

        await Assert.ThrowsAsync<IOException>(() => HandleAsync(EnvelopeFor(job.Id, attempt: JobRetryPolicy.MaxRetries)));

        var stored = await ReloadAsync(job.Id);
        Assert.That(stored.State, Is.EqualTo(JobState.Pending));
        Assert.That(stored.Error, Is.Null);
    }

    [Test]
    public async Task HandleAsync_WhenTheInnerHandlerFailsOnTheLastRetry_FailsTheJobWithTheFailure()
    {
        var job = await SeedJobAsync();
        _behaviour.Run = _ => throw new IOException("repo-add could not take its lock.");

        await Assert.ThrowsAsync<IOException>(() =>
            HandleAsync(EnvelopeFor(job.Id, attempt: JobRetryPolicy.MaxRetries + 1)));

        var stored = await ReloadAsync(job.Id);
        Assert.That(stored.State, Is.EqualTo(JobState.Failed));
        Assert.That(stored.Error, Is.EqualTo("repo-add could not take its lock."));
    }

    [Test]
    public async Task HandleAsync_WhenTheInnerHandlerFails_DiscardsWhatItLeftUnsaved()
    {
        var job = await SeedJobAsync();
        _behaviour.Run = _ =>
        {
            _db.Users.Add(new User { DisplayName = "half-done", NormalizedDisplayName = "HALF-DONE", Email = "half-done@example.com" });
            throw new IOException("Lost the connection.");
        };

        await Assert.ThrowsAsync<IOException>(() => HandleAsync(EnvelopeFor(job.Id)));

        await using var db = new PacmanManagerDbContext(_dbOptions);
        Assert.That(await db.Users.CountAsync(), Is.Zero);
    }

    [Test]
    public async Task HandleAsync_WithoutAJobIdHeader_RejectsWithoutRunning()
    {
        await SeedJobAsync();

        await Assert.ThrowsAsync<JobRejectedException>(() => HandleAsync(EnvelopeFor(null)));

        Assert.That(_behaviour.Runs, Is.Empty);
    }

    [Test]
    public async Task HandleAsync_WithAJobIdHeaderThatIsNotAGuid_RejectsWithoutRunning()
    {
        await SeedJobAsync();
        var envelope = EnvelopeFor(null);
        envelope.Headers[JobEnvelopeHeaders.JobId] = "not-a-guid";

        await Assert.ThrowsAsync<JobRejectedException>(() => HandleAsync(envelope));

        Assert.That(_behaviour.Runs, Is.Empty);
    }

    [Test]
    public async Task HandleAsync_NamingNoJob_RejectsWithoutRunning()
    {
        await SeedJobAsync();

        await Assert.ThrowsAsync<JobRejectedException>(() => HandleAsync(EnvelopeFor(Guid.NewGuid())));

        Assert.That(_behaviour.Runs, Is.Empty);
    }

    [Test]
    public async Task HandleAsync_ForAJobHoldingAnotherMessageType_FailsTheJobAndRejectsWithoutRunning()
    {
        var job = await SeedJobAsync(Job.For(new OtherCommand("other"), null));

        await Assert.ThrowsAsync<JobRejectedException>(() => HandleAsync(EnvelopeFor(job.Id)));

        var stored = await ReloadAsync(job.Id);
        Assert.That(_behaviour.Runs, Is.Empty);
        Assert.That(stored.State, Is.EqualTo(JobState.Failed));
        Assert.That(stored.Error, Does.Contain(nameof(OtherCommand)));
    }

    [TestCase(JobState.Completed)]
    [TestCase(JobState.Failed)]
    public async Task HandleAsync_ForAFinishedJob_DoesNotRunItAgain(JobState state)
    {
        var job = Job.For(new TestCommand("stored"), null);
        job.State = state;
        await SeedJobAsync(job);

        await HandleAsync(EnvelopeFor(job.Id));

        Assert.That(_behaviour.Runs, Is.Empty);
        Assert.That((await ReloadAsync(job.Id)).State, Is.EqualTo(state));
    }
}
