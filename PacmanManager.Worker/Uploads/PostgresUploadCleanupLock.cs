using Npgsql;

namespace PacmanManager.Worker.Uploads;

/// <summary>
/// The <see cref="IUploadCleanupLock"/> every Worker replica shares: a session-level Postgres advisory
/// lock, tried in the two-key form <c>pg_try_advisory_lock(key1, key2)</c>.
/// </summary>
/// <remarks>
/// <para>
/// <c>key1</c> is <see cref="UploadCleanupKey"/>, naming the lock's purpose, apart from the repository
/// database locks' own <c>key1</c>. Postgres keeps one-key and two-key advisory locks apart, and
/// Wolverine takes its own in the one-key space, so the two never meet. There is only one upload
/// directory, so <c>key2</c> is always <see cref="UploadDirectoryKey"/>.
/// </para>
/// <para>
/// Each <see cref="TryAcquireAsync"/> opens a connection of its own, never one a <c>DbContext</c> is
/// using, and holds it until the handle is disposed. Those connections are not pooled: a pooled
/// connection that was closed keeps its session, and with it the lock, until it is next reused. Not
/// pooling them means closing one ends its session, and a replica that dies ends every session it
/// held, so Postgres releases the lock and a crashed replica cannot stop every other one sweeping.
/// </para>
/// <para>
/// Registered as a singleton, since it owns the data source its connections come from.
/// </para>
/// </remarks>
public sealed class PostgresUploadCleanupLock : IUploadCleanupLock, IAsyncDisposable, IDisposable
{
    /// <summary>
    /// The first key of the upload cleanup lock, naming its purpose. Declared here and nowhere else.
    /// </summary>
    internal const int UploadCleanupKey = 0x55_50_4C_44; // "UPLD"

    /// <summary>
    /// The second key of the upload cleanup lock: there is one upload directory, so one lock.
    /// </summary>
    internal const int UploadDirectoryKey = 0;

    private readonly NpgsqlDataSource _dataSource;

    /// <summary>
    /// Creates a lock that connects to the database <paramref name="connectionString"/> names.
    /// </summary>
    /// <param name="connectionString">
    /// A Npgsql connection string. Any pooling it asks for is turned off, as the remarks explain.
    /// </param>
    public PostgresUploadCleanupLock(string connectionString)
    {
        var builder = new NpgsqlConnectionStringBuilder(connectionString) { Pooling = false };
        _dataSource = NpgsqlDataSource.Create(builder);
    }

    /// <inheritdoc />
    public async Task<IAsyncDisposable?> TryAcquireAsync(CancellationToken cancellationToken)
    {
        var connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        try
        {
            // Should the token cancel after Postgres granted the lock but before the answer arrived,
            // closing the connection below ends the session and releases it.
            await using var command = new NpgsqlCommand("SELECT pg_try_advisory_lock($1, $2)", connection);
            command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = UploadCleanupKey });
            command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = UploadDirectoryKey });
            var acquired = (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
            if (acquired)
            {
                return new Handle(connection);
            }
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }

        await connection.DisposeAsync();
        return null;
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync() => _dataSource.DisposeAsync();

    /// <inheritdoc />
    public void Dispose() => _dataSource.Dispose();

    /// <summary>
    /// Unlocks and closes the lock's connection exactly once, however many times it is disposed.
    /// </summary>
    private sealed class Handle(NpgsqlConnection connection) : IAsyncDisposable
    {
        private int _released;

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _released, 1) != 0)
            {
                return;
            }

            try
            {
                await using var command = new NpgsqlCommand("SELECT pg_advisory_unlock($1, $2)", connection);
                command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = UploadCleanupKey });
                command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = UploadDirectoryKey });
                await command.ExecuteNonQueryAsync();
            }
            catch (NpgsqlException)
            {
                // The connection is already broken, and its session with it: Postgres has released
                // the lock. Closing the connection is all that is left to do.
            }
            finally
            {
                await connection.DisposeAsync();
            }
        }
    }
}
