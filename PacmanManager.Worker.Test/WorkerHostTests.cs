using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using PacmanManager.Commands;
using PacmanManager.Entities;
using PacmanManager.Packages;
using PacmanManager.Worker.Jobs;
using PacmanManager.Worker.Uploads;
using Wolverine;
using Wolverine.Tracking;

namespace PacmanManager.Worker.Test;

public class WorkerHostTests
{
    private const string RabbitMq = "amqp://pacmanmanager.worker:password@rabbitmq:5672";
    private const string Database = "Server=postgres;Database=pacmanmanager;User Id=pacmanmanager;Password=password;";

    private string _dataDir = null!;

    [SetUp]
    public void SetUp()
    {
        _dataDir = Path.Combine(Path.GetTempPath(), $"pacmanmanager-worker-host-{Guid.NewGuid():N}");
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_dataDir))
        {
            Directory.Delete(_dataDir, recursive: true);
        }
    }

    private static HostApplicationBuilder CreateBuilder(IDictionary<string, string?> settings)
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Configuration.AddInMemoryCollection(settings);
        return builder;
    }

    private async Task<IHost> StartWorkerAsync(IDictionary<string, string?> settings)
    {
        var host = BuildWorker(settings);
        await host.StartAsync();
        return host;
    }

    private IHost BuildWorker(IDictionary<string, string?> settings)
    {
        // The host creates libalpm's directories under DATA_DIR as it starts.
        settings.TryAdd(WorkerHost.DataDirKey, _dataDir);
        var builder = CreateBuilder(settings).ConfigureWorker();
        // Neither the broker nor Postgres is running here: the endpoints and message storage are
        // configured as in production, but nothing connects to them.
        builder.Services.DisableAllExternalWolverineTransports();
        builder.Services.DisableAllWolverineMessagePersistence();
        return builder.Build();
    }

    private static IEnumerable<Uri> ListenerUris(IHost host) =>
        host.GetRuntime().Options.Transports.AllEndpoints()
            .Where(e => e.IsListener)
            .Select(e => e.Uri);

    [Test]
    public async Task ConfigureWorker_ListensOnTheDefaultRabbitMqQueue()
    {
        using var host = await StartWorkerAsync(new Dictionary<string, string?>
        {
            ["ConnectionStrings:pacmanmanager"] = Database,
            ["ConnectionStrings:rabbitmq"] = RabbitMq,
        });

        Assert.That(ListenerUris(host),
            Does.Contain(new Uri($"rabbitmq://queue/{MessagingConfig.DefaultQueueName}")));
        await host.StopAsync();
    }

    [Test]
    public async Task ConfigureWorker_ListensOnTheConfiguredRabbitMqQueue()
    {
        using var host = await StartWorkerAsync(new Dictionary<string, string?>
        {
            ["ConnectionStrings:pacmanmanager"] = Database,
            ["ConnectionStrings:rabbitmq"] = RabbitMq,
            ["Messaging:QueueName"] = "some.other.queue",
        });

        Assert.That(ListenerUris(host), Does.Contain(new Uri("rabbitmq://queue/some.other.queue")));
        Assert.That(ListenerUris(host),
            Does.Not.Contain(new Uri($"rabbitmq://queue/{MessagingConfig.DefaultQueueName}")));
        await host.StopAsync();
    }

    [Test]
    public async Task ConfigureWorker_RegistersPacmanManagerDbContextAgainstTheConfiguredDatabase()
    {
        using var host = await StartWorkerAsync(new Dictionary<string, string?>
        {
            ["ConnectionStrings:pacmanmanager"] = Database,
            ["ConnectionStrings:rabbitmq"] = RabbitMq,
        });

        using (var scope = host.Services.CreateScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<PacmanManagerDbContext>();

            Assert.Multiple(() =>
            {
                Assert.That(context.Database.ProviderName, Is.EqualTo("Npgsql.EntityFrameworkCore.PostgreSQL"));
                Assert.That(context.Database.GetConnectionString(), Does.Contain("Database=pacmanmanager"));
            });
        }

        await host.StopAsync();
    }

    [Test]
    public async Task ConfigureWorker_HandlesPublishPackageCommand_WithPublishPackageJobHandler()
    {
        using var host = await StartWorkerAsync(new Dictionary<string, string?>
        {
            ["ConnectionStrings:pacmanmanager"] = Database,
            ["ConnectionStrings:rabbitmq"] = RabbitMq,
        });

        var chain = host.GetRuntime().Handlers.ChainFor<PublishPackageCommand>();

        Assert.That(chain, Is.Not.Null);
        Assert.That(chain!.Handlers.Select(h => h.HandlerType), Does.Contain(typeof(PublishPackageJobHandler)));
        await host.StopAsync();
    }

    [Test]
    public async Task ConfigureWorker_BuildsTheHandlerForPublishPackageCommand()
    {
        // Wolverine generates and compiles a handler's code when its first message arrives, and
        // refuses one whose dependencies it can only locate at run time, so build it here rather than
        // finding out from a stuck job.
        using var host = await StartWorkerAsync(new Dictionary<string, string?>
        {
            ["ConnectionStrings:pacmanmanager"] = Database,
            ["ConnectionStrings:rabbitmq"] = RabbitMq,
        });

        Assert.That(host.GetRuntime().Handlers.HandlerFor<PublishPackageCommand>(), Is.Not.Null);
        await host.StopAsync();
    }

    [Test]
    public async Task ConfigureWorker_RegistersThePackagePublisher_AndCreatesLibalpmsDirectoriesUnderDataDir()
    {
        using var host = await StartWorkerAsync(new Dictionary<string, string?>
        {
            ["ConnectionStrings:pacmanmanager"] = Database,
            ["ConnectionStrings:rabbitmq"] = RabbitMq,
        });

        using (var scope = host.Services.CreateScope())
        {
            Assert.That(scope.ServiceProvider.GetRequiredService<IPackagePublisher>(), Is.Not.Null);
        }

        Assert.That(Directory.Exists(Path.Combine(_dataDir, "libalpm", "local")), Is.True);
        await host.StopAsync();
    }

    [Test]
    public void ConfigureWorker_WithoutADatabaseConnectionString_Throws()
    {
        var builder = CreateBuilder(new Dictionary<string, string?>
        {
            ["ConnectionStrings:rabbitmq"] = RabbitMq,
        });

        var ex = Assert.Throws<MissingConfigurationException>(() => builder.ConfigureWorker());
        Assert.That(ex.Key, Is.EqualTo("ConnectionStrings:pacmanmanager"));
    }

    [Test]
    public void ConfigureWorker_WithoutARabbitMqConnectionString_Throws()
    {
        var builder = CreateBuilder(new Dictionary<string, string?>
        {
            ["ConnectionStrings:pacmanmanager"] = Database,
        });

        var ex = Assert.Throws<MissingConfigurationException>(() => builder.ConfigureWorker());
        Assert.That(ex.Key, Is.EqualTo("ConnectionStrings:rabbitmq"));
    }

    [Test]
    public async Task ConfigureWorker_SchedulesTheUploadCleanup()
    {
        using var host = await StartWorkerAsync(new Dictionary<string, string?>
        {
            ["ConnectionStrings:pacmanmanager"] = Database,
            ["ConnectionStrings:rabbitmq"] = RabbitMq,
        });

        using (var scope = host.Services.CreateScope())
        {
            Assert.Multiple(() =>
            {
                Assert.That(scope.ServiceProvider.GetRequiredService<IUploadCleanup>(), Is.InstanceOf<UploadCleanup>());
                Assert.That(host.Services.GetServices<IHostedService>(), Has.Some.InstanceOf<UploadCleanupService>());
                Assert.That(host.Services.GetRequiredService<IUploadCleanupLock>(), Is.InstanceOf<PostgresUploadCleanupLock>());
            });
        }

        await host.StopAsync();
    }

    [Test]
    public async Task ConfigureWorker_BindsTheUploadCleanupSettings()
    {
        using var host = await StartWorkerAsync(new Dictionary<string, string?>
        {
            ["ConnectionStrings:pacmanmanager"] = Database,
            ["ConnectionStrings:rabbitmq"] = RabbitMq,
            ["UploadCleanup:Interval"] = "00:15:00",
            ["UploadCleanup:MinimumAge"] = "02:00:00",
        });

        var config = host.Services.GetRequiredService<IOptions<UploadCleanupConfig>>().Value;

        Assert.Multiple(() =>
        {
            Assert.That(config.Interval, Is.EqualTo(TimeSpan.FromMinutes(15)));
            Assert.That(config.MinimumAge, Is.EqualTo(TimeSpan.FromHours(2)));
        });
        await host.StopAsync();
    }

    [TestCase("UploadCleanup:Interval", "00:00:00")]
    [TestCase("UploadCleanup:MinimumAge", "-00:01:00")]
    public async Task ConfigureWorker_WithInvalidUploadCleanupSettings_FailsToStart(string key, string value)
    {
        using var host = BuildWorker(new Dictionary<string, string?>
        {
            ["ConnectionStrings:pacmanmanager"] = Database,
            ["ConnectionStrings:rabbitmq"] = RabbitMq,
            [key] = value,
        });

        await Assert.ThrowsAsync<OptionsValidationException>(() => host.StartAsync());
    }
}
