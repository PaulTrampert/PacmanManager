using JasperFx;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using PacmanManager.CliTools;
using PacmanManager.Entities;
using PacmanManager.Packages;
using PacmanManager.Packages.Infrastructure;
using PacmanManager.Packages.LibAlpm;
using PacmanManager.Worker.Jobs;
using PacmanManager.Worker.Uploads;
using Serilog;
using Wolverine;
using Wolverine.EntityFrameworkCore;
using Wolverine.Postgresql;
using Wolverine.RabbitMQ;

namespace PacmanManager.Worker;

/// <summary>
/// Configures the Worker's host, kept apart from <c>Program</c> so that tests build the same host the
/// process runs.
/// </summary>
public static class WorkerHost
{
    /// <summary>
    /// The configuration key naming the data directory, which the Worker shares with RepoHost. Read
    /// from the <c>DATA_DIR</c> environment variable in a running process.
    /// </summary>
    public const string DataDirKey = "DATA_DIR";

    /// <summary>
    /// Adds the Worker's logging, its database, publishing packages and its messaging, with the jobs'
    /// error policies, and its
    /// scheduled upload cleanup to <paramref name="builder"/>.
    /// </summary>
    /// <remarks>
    /// <see cref="PacmanManagerDbContext"/> is enlisted in Wolverine's EF Core integration, with
    /// Wolverine's message storage in the same Postgres database, as RepoHost's is: the messages a
    /// handler sends are written to the outbox by the same <c>SaveChangesAsync</c> as its rows, and
    /// commit or roll back with them. Wolverine creates or updates its storage tables, in
    /// <see cref="DatabaseConfig.WolverineSchema"/>, when the host starts.
    /// </remarks>
    /// <param name="builder">The host being built.</param>
    /// <returns>The same builder.</returns>
    /// <exception cref="MissingConfigurationException">
    /// <c>ConnectionStrings:pacmanmanager</c> or <c>ConnectionStrings:rabbitmq</c> is not configured.
    /// </exception>
    /// <exception cref="OptionsValidationException">
    /// When the host starts, if <see cref="UploadCleanupConfig"/> has an interval that is not positive or
    /// a minimum age that is negative.
    /// </exception>
    public static HostApplicationBuilder ConfigureWorker(this HostApplicationBuilder builder)
    {
        builder.Services.AddSerilog((_, logger) => logger.ReadFrom.Configuration(builder.Configuration));

        var database = RequireConnectionString(builder.Configuration, DatabaseConfig.ConnectionStringName);
        var rabbitMq = RequireConnectionString(builder.Configuration, MessagingConfig.ConnectionStringName);

        var messaging = builder.Configuration.GetSection(MessagingConfig.Section).Get<MessagingConfig>()
                        ?? new MessagingConfig();

        builder.Services.AddDbContextWithWolverineIntegration<PacmanManagerDbContext>(
            opts => opts.UseNpgsql(database), DatabaseConfig.WolverineSchema);

        // Publishing packages, with the same services RepoHost uses, against the DATA_DIR the two share.
        var dataDir = builder.Configuration[DataDirKey] ?? EnvironmentVariables.DataDir;
        builder.Services.Configure<PacmanConfigSettings>(options => options.DataDir = dataDir);
        builder.Services.AddCliToolRunner().AddCliOutputLogger();
        builder.Services.AddPacmanPackages();
        builder.Services.AddHostedService<PacmanDirectoriesInitializer>();

        // Every change to a repository's database takes the lock RepoHost takes, across processes.
        builder.Services.AddSingleton<IRepositoryDatabaseLock>(_ => new PostgresRepositoryDatabaseLock(database));

        builder.UseWolverine(opts =>
        {
            // Handlers are discovered in this assembly, whichever assembly started the process: a
            // test host's entry assembly is the test runner's.
            opts.ApplicationAssembly = typeof(WorkerHost).Assembly;

            opts.PersistMessagesWithPostgresql(database, DatabaseConfig.WolverineSchema);
            opts.AutoBuildMessageStorageOnStartup = AutoCreate.CreateOrUpdate;
            opts.UseEntityFrameworkCoreTransactions();

            opts.UseRabbitMq(new Uri(rabbitMq)).AutoProvision();
            opts.Policies.UseDurableOutboxOnAllSendingEndpoints();
            opts.ListenToRabbitQueue(messaging.QueueName);

            opts.AddJobErrorPolicies();

            // The publisher's dependencies include factory registrations (libalpm's Lazy<ILibAlpm>,
            // the CLI output handlers), which Wolverine's generated handler code cannot construct
            // inline. Resolving the publisher itself from the container, scoped to the message, keeps
            // those registrations as they are.
            opts.CodeGeneration.AlwaysUseServiceLocationFor<IPackagePublisher>();
        });

        builder.AddUploadCleanup(database);

        return builder;
    }

    /// <summary>
    /// Registers the sweep that deletes abandoned uploads, and what it needs from
    /// <c>PacmanManager.Packages</c> to find them.
    /// </summary>
    /// <param name="builder">The host being built.</param>
    /// <param name="database">The connection string of the database the replicas' sweep lock is taken in.</param>
    private static void AddUploadCleanup(this HostApplicationBuilder builder, string database)
    {
        builder.Services.TryAddSingleton<IFileSystem, PhysicalFileSystem>();
        builder.Services.TryAddSingleton<IPackagePathResolver, PackagePathResolver>();
        builder.Services.TryAddSingleton(TimeProvider.System);

        builder.Services.AddOptions<UploadCleanupConfig>()
            .Bind(builder.Configuration.GetSection(UploadCleanupConfig.Section))
            .Validate(c => c.Interval > TimeSpan.Zero, $"{UploadCleanupConfig.Section}:Interval must be positive.")
            .Validate(c => c.MinimumAge >= TimeSpan.Zero, $"{UploadCleanupConfig.Section}:MinimumAge must not be negative.")
            .ValidateOnStart();

        builder.Services.AddSingleton<IUploadCleanupLock>(_ => new PostgresUploadCleanupLock(database));
        builder.Services.AddScoped<IUploadCleanup, UploadCleanup>();
        builder.Services.AddHostedService<UploadCleanupService>();
    }

    private static string RequireConnectionString(IConfiguration configuration, string name)
    {
        var value = configuration.GetConnectionString(name);
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new MissingConfigurationException($"ConnectionStrings:{name}");
        }

        return value;
    }
}
