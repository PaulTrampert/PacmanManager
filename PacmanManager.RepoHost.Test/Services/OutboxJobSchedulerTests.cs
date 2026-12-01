using System.Text;
using System.Text.Json;
using DotNet.Testcontainers.Networks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using PacmanManager.Commands;
using PacmanManager.Entities;
using PacmanManager.RepoHost.Config;
using PacmanManager.RepoHost.Models;
using PacmanManager.RepoHost.Services;
using PacmanManager.RepoHost.Test.Containers;
using PacmanManager.TestUtils;
using RabbitMQ.Client;

namespace PacmanManager.RepoHost.Test.Services;

/// <summary>
/// <see cref="OutboxJobScheduler"/> in Wolverine as <see cref="MessagingServiceCollectionExtensions.AddMessaging"/>
/// configures it, against a real Postgres and RabbitMQ: the job row and the command reach the
/// database and the Worker's queue together, or neither does.
/// </summary>
/// <remarks>
/// The queue is read directly with the RabbitMQ client, so what is asserted is what the Worker would
/// receive. The fixture names its own queue through <see cref="MessagingConfig.WorkerQueueName"/>, so
/// that it also shows the command is routed to whichever queue configuration names.
/// </remarks>
[TestFixture]
public class OutboxJobSchedulerTests
{
    private const string QueueName = "pacmanmanager-test-job-scheduler";

    /// <summary>How long a message that should arrive is given before the test fails.</summary>
    private static readonly TimeSpan ArrivesWithin = TimeSpan.FromSeconds(15);

    /// <summary>How long a message that should never arrive is waited for.</summary>
    private static readonly TimeSpan AbsentFor = TimeSpan.FromSeconds(3);

    private INetwork _network = null!;
    private DatabaseContainer _database = null!;
    private RabbitMqContainer _rabbitMq = null!;
    private IHost _host = null!;
    private IConnection _rabbitConnection = null!;
    private IChannel _channel = null!;

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        _network = TestNetworks.Build();
        _database = new DatabaseContainer(_network);
        _rabbitMq = new RabbitMqContainer(_network, DirUtils.FindSolutionDirectory());
        await Task.WhenAll(_database.StartAsync(await TestImages.Migrations.GetAsync()), _rabbitMq.StartAsync());

        var builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            [$"ConnectionStrings:{ConnectionStringIds.Database}"] = _database.LocalConnectionString,
            [$"ConnectionStrings:{ConnectionStringIds.RabbitMq}"] = _rabbitMq.LocalConnectionString,
            [$"{MessagingConfig.Section}:{nameof(MessagingConfig.WorkerQueueName)}"] = QueueName,
        });
        builder.Services.AddMessaging(builder.Configuration);
        builder.Services.AddScoped<IJobScheduler, OutboxJobScheduler>();
        _host = builder.Build();
        await _host.StartAsync();

        _rabbitConnection = await new ConnectionFactory { Uri = new Uri(_rabbitMq.LocalConnectionString) }
            .CreateConnectionAsync();
        _channel = await _rabbitConnection.CreateChannelAsync();
    }

    [OneTimeTearDown]
    public async Task OneTimeTearDown()
    {
        await _channel.DisposeAsync();
        await _rabbitConnection.DisposeAsync();
        await _host.StopAsync();
        _host.Dispose();
        await _rabbitMq.DisposeAsync();
        await _database.DisposeAsync();
        await _network.DisposeAsync();
    }

    [SetUp]
    public async Task SetUp()
    {
        await _channel.QueuePurgeAsync(QueueName);
    }

    [TearDown]
    public async Task TearDown()
    {
        await using var scope = _host.Services.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<PacmanManagerDbContext>();
        await dbContext.Jobs.ExecuteDeleteAsync();
        await dbContext.Users.ExecuteDeleteAsync();
    }

    [Test]
    public async Task ScheduleAsync_CommitsAPendingJobHoldingTheCommand()
    {
        // Arrange
        var userId = await GivenUserAsync();
        var command = NewCommand();
        var repository = new AffectedEntity { Type = JobEntityType.Repository, Id = command.RepositoryId };

        // Act
        var scheduled = await ScheduleAsync(command, userId, repository);

        // Assert
        await using var scope = _host.Services.CreateAsyncScope();
        var stored = await scope.ServiceProvider.GetRequiredService<PacmanManagerDbContext>().Jobs
            .Include(j => j.AffectedEntities)
            .SingleAsync(j => j.Id == scheduled.Id);
        Assert.Multiple(() =>
        {
            Assert.That(stored.State, Is.EqualTo(JobState.Pending));
            Assert.That(stored.UserId, Is.EqualTo(userId));
            Assert.That(stored.As<PublishPackageCommand>().Message, Is.EqualTo(command));
            Assert.That(stored.AffectedEntities.Select(e => (e.EntityType, e.EntityId)),
                Is.EqualTo(new[] { (JobEntityType.Repository, command.RepositoryId) }));
        });
    }

    [Test]
    public async Task ScheduleAsync_SendsTheCommandToTheWorkersQueue_WithTheJobsIdInItsEnvelope()
    {
        // Arrange
        var userId = await GivenUserAsync();
        var command = NewCommand();

        // Act
        var scheduled = await ScheduleAsync(command, userId);

        // Assert
        var received = await ReceiveAsync(ArrivesWithin);
        Assert.That(received, Is.Not.Null, "The command reached the queue.");
        var (body, headers) = received!.Value;
        Assert.Multiple(() =>
        {
            Assert.That(JsonSerializer.Deserialize<PublishPackageCommand>(body, JsonSerializerOptions.Web),
                Is.EqualTo(command));
            Assert.That(headers.TryGetValue(JobEnvelopeHeaders.JobId, out var jobId), Is.True);
            Assert.That(jobId is byte[] bytes ? Encoding.UTF8.GetString(bytes) : jobId?.ToString(),
                Is.EqualTo(scheduled.Id.ToString()));
        });
    }

    [Test]
    public async Task ScheduleAsync_ThatFailsToCommit_RecordsNoJobAndSendsNothing()
    {
        // Arrange: no such user, so the job's foreign key refuses the commit.
        var command = NewCommand();

        // Act
        await Assert.CatchAsync<DbUpdateException>(async () => await ScheduleAsync(command, Guid.NewGuid()));

        // Assert
        await using var scope = _host.Services.CreateAsyncScope();
        var anyJob = await scope.ServiceProvider.GetRequiredService<PacmanManagerDbContext>().Jobs.AnyAsync();
        var received = await ReceiveAsync(AbsentFor);
        var outgoing = await CountOutgoingEnvelopesAsync();
        Assert.Multiple(() =>
        {
            Assert.That(anyJob, Is.False, "No job without its message.");
            Assert.That(received, Is.Null, "No message without its job.");
            Assert.That(outgoing, Is.Zero, "Nor one left in the outbox to send later.");
        });
    }

    private static PublishPackageCommand NewCommand() => new()
    {
        RepositoryId = Guid.CreateVersion7(),
        PackageFilePath = $"/data/tmp/package-uploads/{Guid.CreateVersion7()}.upload",
    };

    private async Task<PacmanManager.Entities.Job> ScheduleAsync(PublishPackageCommand command, Guid? userId,
        params AffectedEntity[] affectedEntities)
    {
        await using var scope = _host.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IJobScheduler>()
            .ScheduleAsync(command, userId, affectedEntities);
    }

    private async Task<Guid> GivenUserAsync()
    {
        await using var scope = _host.Services.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<PacmanManagerDbContext>();
        var name = $"scheduler-{Guid.NewGuid():N}";
        var user = dbContext.Users.Add(new User
            { DisplayName = name, NormalizedDisplayName = name.ToUpperInvariant(), Email = $"{name}@test.com" }).Entity;
        await dbContext.SaveChangesAsync();
        return user.Id;
    }

    /// <summary>
    /// Waits up to <paramref name="within"/> for a message on the test queue.
    /// </summary>
    /// <returns>The message's body and headers, or <c>null</c> if none arrived.</returns>
    private async Task<(string Body, IDictionary<string, object?> Headers)?> ReceiveAsync(TimeSpan within)
    {
        var deadline = DateTime.UtcNow + within;
        do
        {
            var result = await _channel.BasicGetAsync(QueueName, autoAck: true);
            if (result is not null)
            {
                return (Encoding.UTF8.GetString(result.Body.Span),
                    result.BasicProperties.Headers ?? new Dictionary<string, object?>());
            }

            await Task.Delay(TimeSpan.FromMilliseconds(100));
        } while (DateTime.UtcNow < deadline);

        return null;
    }

    private async Task<long> CountOutgoingEnvelopesAsync()
    {
        await using var connection = new NpgsqlConnection(_database.LocalConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            $"select count(*) from {MessagingServiceCollectionExtensions.WolverineSchema}.wolverine_outgoing_envelopes",
            connection);
        return (long)(await command.ExecuteScalarAsync())!;
    }
}
