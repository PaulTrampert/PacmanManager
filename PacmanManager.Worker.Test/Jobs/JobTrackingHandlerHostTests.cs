using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using PacmanManager.Commands;
using PacmanManager.Entities;
using PacmanManager.Worker.Jobs;
using Wolverine;
using Wolverine.EntityFrameworkCore;
using Wolverine.Tracking;

namespace PacmanManager.Worker.Test.Jobs;

/// <summary>
/// Runs <see cref="TestCommandJobHandler"/> inside Wolverine, as a closed subclass of
/// <see cref="JobTrackingHandler{TMessage}"/> found by ordinary handler discovery, under the jobs' error
/// policies. The retries' delays are zero so the retries can be exhausted quickly; their number is
/// <see cref="JobRetryPolicy.MaxRetries"/>.
/// </summary>
public class JobTrackingHandlerHostTests
{
    private string _databaseName = null!;
    private TestJobBehaviour _behaviour = null!;
    private IHost _host = null!;

    [SetUp]
    public async Task SetUp()
    {
        _databaseName = Guid.NewGuid().ToString();
        _behaviour = new TestJobBehaviour();

        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        // Registered as the Worker registers it, so Wolverine builds the handler as it does there.
        builder.Services.AddDbContextWithWolverineIntegration<PacmanManagerDbContext>(
            opts => opts.UseInMemoryDatabase(_databaseName));
        builder.Services.AddSingleton(_behaviour);
        builder.UseWolverine(opts =>
        {
            opts.ApplicationAssembly = typeof(JobTrackingHandlerHostTests).Assembly;
            opts.AddJobErrorPolicies(JobRetryPolicy.Delays.Select(_ => TimeSpan.Zero).ToList());
        });

        _host = builder.Build();
        await _host.StartAsync();
    }

    [TearDown]
    public async Task TearDown()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    private async Task<Job> SeedJobAsync()
    {
        using var scope = _host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PacmanManagerDbContext>();
        var job = Job.For(new TestCommand("stored"), null);
        db.Jobs.Add(job);
        await db.SaveChangesAsync();
        return job;
    }

    private async Task<Job> ReloadAsync(Guid id)
    {
        using var scope = _host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PacmanManagerDbContext>();
        return await db.Jobs.AsNoTracking().SingleAsync(j => j.Id == id);
    }

    private Task SendAsync(DeliveryOptions options) =>
        _host.TrackActivity()
            .DoNotAssertOnExceptionsDetected()
            .Timeout(TimeSpan.FromSeconds(30))
            .SendMessageAndWaitAsync(new TestCommand("wire"), options);

    private static DeliveryOptions ForJob(Guid jobId) =>
        new DeliveryOptions().WithHeader(JobEnvelopeHeaders.JobId, jobId.ToString());

    [Test]
    public async Task ASentCommand_RunsThroughItsClosedJobTrackingHandler_AndCompletesTheJob()
    {
        var job = await SeedJobAsync();

        await SendAsync(ForJob(job.Id));

        Assert.That(_behaviour.Runs, Has.Count.EqualTo(1));
        Assert.That((await ReloadAsync(job.Id)).State, Is.EqualTo(JobState.Completed));
    }

    [Test]
    public async Task ARejection_FailsTheJobWithoutTheInnerHandlerRunningAgain()
    {
        var job = await SeedJobAsync();
        _behaviour.Run = _ => throw new JobRejectedException("Unsupported architecture.");

        await SendAsync(ForJob(job.Id));

        var stored = await ReloadAsync(job.Id);
        Assert.That(_behaviour.Runs, Has.Count.EqualTo(1));
        Assert.That(stored.State, Is.EqualTo(JobState.Failed));
        Assert.That(stored.Error, Is.EqualTo("Unsupported architecture."));
    }

    [Test]
    public async Task AFailure_IsRetriedMaxRetriesTimes_ThenFailsTheJob()
    {
        var job = await SeedJobAsync();
        _behaviour.Run = _ => throw new IOException("Still down.");

        await SendAsync(ForJob(job.Id));

        var stored = await ReloadAsync(job.Id);
        Assert.That(_behaviour.Runs, Has.Count.EqualTo(JobRetryPolicy.MaxRetries + 1));
        Assert.That(stored.State, Is.EqualTo(JobState.Failed));
        Assert.That(stored.Error, Is.EqualTo("Still down."));
    }

    [Test]
    public async Task AFailureThatClearsOnARetry_CompletesTheJob()
    {
        var job = await SeedJobAsync();
        _behaviour.Run = _ => _behaviour.Runs.Count < 3
            ? throw new IOException("Briefly down.")
            : Task.FromResult(Enumerable.Empty<AffectedEntity>());

        await SendAsync(ForJob(job.Id));

        var stored = await ReloadAsync(job.Id);
        Assert.That(_behaviour.Runs, Has.Count.EqualTo(3));
        Assert.That(stored.State, Is.EqualTo(JobState.Completed));
        Assert.That(stored.Error, Is.Null);
    }

    [Test]
    public async Task ACommandWithoutAJobId_IsNotRunOrRetried()
    {
        await SeedJobAsync();

        var session = await _host.TrackActivity()
            .DoNotAssertOnExceptionsDetected()
            .Timeout(TimeSpan.FromSeconds(30))
            .SendMessageAndWaitAsync(new TestCommand("wire"));

        Assert.That(_behaviour.Runs, Is.Empty);
        Assert.That(session.MovedToErrorQueue.SingleMessage<TestCommand>(), Is.EqualTo(new TestCommand("wire")));
    }
}
