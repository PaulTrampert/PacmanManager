using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using DotNet.Testcontainers.Images;
using Npgsql;
using PacmanManager.Worker.Uploads;

namespace PacmanManager.Worker.Test.Uploads;

/// <summary>
/// Tests for <see cref="PostgresUploadCleanupLock"/> against a real Postgres.
/// </summary>
/// <remarks>
/// Each test builds two lock instances over the same database, as two Worker replicas would, so that
/// what excludes is Postgres and not anything one instance shares in memory.
/// </remarks>
[TestFixture]
public class PostgresUploadCleanupLockTests
{
    private const string Username = "pacmanmanager";
    private const string Password = "password";

    private IContainer _postgres = null!;
    private string _connectionString = null!;
    private PostgresUploadCleanupLock _first = null!;
    private PostgresUploadCleanupLock _second = null!;

    [OneTimeSetUp]
    public async Task StartPostgres()
    {
        _postgres = new ContainerBuilder(new DockerImage("postgres:18"))
            .WithEnvironment("POSTGRES_USER", Username)
            .WithEnvironment("POSTGRES_PASSWORD", Password)
            .WithPortBinding(5432, true)
            // pg_isready over TCP answers only once the final server is up, not the one initdb runs.
            .WithWaitStrategy(Wait.ForUnixContainer()
                .UntilCommandIsCompleted("pg_isready", "-h", "127.0.0.1", "-U", Username))
            .WithCleanUp(true)
            .Build();
        await _postgres.StartAsync();
        _connectionString =
            $"Host=localhost;Port={_postgres.GetMappedPublicPort(5432)};Username={Username};Password={Password}";
    }

    [OneTimeTearDown]
    public async Task StopPostgres()
    {
        await _postgres.DisposeAsync();
    }

    [SetUp]
    public void SetUp()
    {
        _first = new PostgresUploadCleanupLock(_connectionString);
        _second = new PostgresUploadCleanupLock(_connectionString);
    }

    [TearDown]
    public async Task TearDown()
    {
        await _first.DisposeAsync();
        await _second.DisposeAsync();
    }

    [Test]
    public async Task TryAcquireAsync_WhenNobodyHoldsIt_Acquires()
    {
        await using var held = await _first.TryAcquireAsync(CancellationToken.None);

        Assert.That(held, Is.Not.Null);
    }

    [Test]
    public async Task TryAcquireAsync_WhileAnotherInstanceHoldsIt_ReturnsNullWithoutWaiting()
    {
        await using var held = await _first.TryAcquireAsync(CancellationToken.None);

        var second = await _second.TryAcquireAsync(CancellationToken.None);

        Assert.That(second, Is.Null);
    }

    [Test]
    public async Task TryAcquireAsync_AfterTheOtherInstanceReleases_Acquires()
    {
        var held = await _first.TryAcquireAsync(CancellationToken.None);
        await held!.DisposeAsync();

        await using var second = await _second.TryAcquireAsync(CancellationToken.None);

        Assert.That(second, Is.Not.Null);
    }

    [Test]
    public async Task TryAcquireAsync_WhenItFails_LeavesNoConnectionOpen()
    {
        await using var held = await _first.TryAcquireAsync(CancellationToken.None);
        var before = await CountOtherConnectionsAsync();

        await _second.TryAcquireAsync(CancellationToken.None);

        Assert.That(await CountOtherConnectionsAsync(), Is.EqualTo(before));
    }

    [Test]
    public async Task DisposeAsync_OnTheHandle_IsSafeToRepeat()
    {
        var held = await _first.TryAcquireAsync(CancellationToken.None);
        await held!.DisposeAsync();

        await Assert.DoesNotThrowAsync(async () => await held.DisposeAsync());
    }

    [Test]
    public async Task TryAcquireAsync_WhenTheHoldingSessionEnds_Acquires()
    {
        // Arrange: the holder's session is terminated, as it would be if its replica died.
        await using var held = await _first.TryAcquireAsync(CancellationToken.None);
        await using (var admin = new NpgsqlConnection(_connectionString))
        {
            await admin.OpenAsync();
            await using var terminate = new NpgsqlCommand(
                "SELECT pg_terminate_backend(pid) FROM pg_locks WHERE locktype = 'advisory' AND granted",
                admin);
            await terminate.ExecuteNonQueryAsync();
        }

        // Act
        await using var second = await _second.TryAcquireAsync(CancellationToken.None);

        // Assert
        Assert.That(second, Is.Not.Null);
    }

    /// <summary>
    /// Counts the sessions open on the server other than the one counting them.
    /// </summary>
    private async Task<long> CountOtherConnectionsAsync()
    {
        await using var connection = new NpgsqlConnection(
            new NpgsqlConnectionStringBuilder(_connectionString) { Pooling = false }.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT count(*) FROM pg_stat_activity WHERE backend_type = 'client backend' AND pid <> pg_backend_pid()",
            connection);
        return (long)(await command.ExecuteScalarAsync())!;
    }
}
