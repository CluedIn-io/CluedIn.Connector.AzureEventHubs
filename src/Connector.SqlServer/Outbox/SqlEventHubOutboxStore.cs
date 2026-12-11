using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Threading.Tasks;
using Dapper;
using Microsoft.Data.SqlClient;

namespace CluedIn.Connector.AzureEventHub.Outbox
{
    // SQL Server implementation of the outbox, in the platform's StreamCache database.
    //
    // Each stream gets, per export target, a plain table (no system versioning, so no history table) with an identity key: rows go out
    // in insert order and are deleted by id once sent. Only one pod drains a stream at a time, using a
    // session-owned sp_getapplock (the same approach as the Data Lake connector's DistributedLockHelper).
    internal sealed class SqlEventHubOutboxStore : IEventHubOutboxStore
    {
        private const int InvalidObjectNameError = 208;
        private const int CommandTimeoutSeconds = 60;

        private readonly string _connectionString;

        // The drain lock lives as long as its connection's session, so that connection is never pooled: a pooled
        // connection returned with the lock still held (e.g. after a failed release) would keep it until reused.
        private readonly string _lockConnectionString;

        public SqlEventHubOutboxStore(string connectionString)
        {
            if (string.IsNullOrWhiteSpace(connectionString))
            {
                throw new ArgumentException("A StreamCache connection string is required.", nameof(connectionString));
            }

            _connectionString = connectionString;
            _lockConnectionString = new SqlConnectionStringBuilder(connectionString) { Pooling = false }.ConnectionString;
        }

        public async Task EnqueueAsync(OutboxStreamKey key, byte[] body)
        {
            await using var connection = await OpenAsync();

            var insertSql = $"INSERT INTO [dbo].[{key.TableName}] ([Body]) VALUES (@Body);";
            var parameters = new DynamicParameters();
            parameters.Add("Body", body, DbType.Binary, size: -1);

            try
            {
                await connection.ExecuteAsync(insertSql, parameters, commandTimeout: CommandTimeoutSeconds);
            }
            catch (SqlException ex) when (ex.Number == InvalidObjectNameError)
            {
                // First record for this stream (or the table was dropped by an archive since): create it and retry.
                await CreateTableAsync(connection, key);
                await connection.ExecuteAsync(insertSql, parameters, commandTimeout: CommandTimeoutSeconds);
            }
        }

        internal static async Task CreateTableAsync(SqlConnection connection, OutboxStreamKey key)
        {
            var table = key.TableName;

            // Several pods can see the first record of a stream at the same time; whoever loses the race gets
            // error 2714 ("already an object named ...") and carries on.
            var createSql = $@"
                IF OBJECT_ID(N'[dbo].[{table}]', N'U') IS NULL
                BEGIN
                    BEGIN TRY
                        CREATE TABLE [dbo].[{table}] (
                            [Id] BIGINT IDENTITY(1,1) NOT NULL,
                            [EnqueuedAt] DATETIME2(3) NOT NULL CONSTRAINT [DF_{table}_EnqueuedAt] DEFAULT SYSUTCDATETIME(),
                            [Body] VARBINARY(MAX) NOT NULL,
                            CONSTRAINT [PK_{table}] PRIMARY KEY CLUSTERED ([Id])
                        );
                    END TRY
                    BEGIN CATCH
                        IF ERROR_NUMBER() <> 2714 THROW;
                    END CATCH
                END";

            await connection.ExecuteAsync(createSql, commandTimeout: CommandTimeoutSeconds);
        }

        public Task<IReadOnlyList<OutboxStreamKey>> ListAsync() => ListAsync(OutboxStreamKey.AllTablesPattern);

        public Task<IReadOnlyList<OutboxStreamKey>> ListAsync(Guid organizationId, Guid streamId) =>
            ListAsync(OutboxStreamKey.StreamTablePattern(organizationId, streamId));

        private async Task<IReadOnlyList<OutboxStreamKey>> ListAsync(string tableNamePattern)
        {
            await using var connection = await OpenAsync();

            var names = await connection.QueryAsync<string>(
                "SELECT [name] FROM sys.tables WHERE [name] LIKE @Pattern;",
                new { Pattern = tableNamePattern },
                commandTimeout: CommandTimeoutSeconds);

            return names
                .Select(name => OutboxStreamKey.TryParseTableName(name, out var key) ? key : null)
                .Where(key => key != null)
                .ToList();
        }

        public async Task<OutboxPeek> PeekAsync(OutboxStreamKey key, int maxCount)
        {
            await using var connection = await OpenAsync();

            var sql = $@"
                SELECT COUNT(*) AS [Count], ISNULL(SUM(CAST(DATALENGTH([Body]) AS BIGINT)), 0) AS [TotalBytes] FROM (SELECT TOP (@MaxCount) [Body] FROM [dbo].[{key.TableName}] ORDER BY [Id]) AS [Waiting];
                SELECT TOP (1) DATEDIFF_BIG(millisecond, [EnqueuedAt], SYSUTCDATETIME()) FROM [dbo].[{key.TableName}] ORDER BY [Id];";

            try
            {
                using var results = await connection.QueryMultipleAsync(sql, new { MaxCount = maxCount }, commandTimeout: CommandTimeoutSeconds);
                var waiting = await results.ReadSingleAsync<(int Count, long TotalBytes)>();
                var oldestAge = await results.ReadSingleOrDefaultAsync<long?>();
                return new OutboxPeek(waiting.Count, waiting.TotalBytes, oldestAge);
            }
            catch (SqlException ex) when (ex.Number == InvalidObjectNameError)
            {
                return new OutboxPeek(0, 0, null);
            }
        }

        public async Task<IReadOnlyList<OutboxRow>> ReadAsync(OutboxStreamKey key, int maxCount, int maxMessageBytes)
        {
            await using var connection = await OpenAsync();

            // Sizes are worked out first from DATALENGTH, which reads no bodies, the same way CombinedMessage.Chunk
            // counts them (each record plus the comma before it, on top of the wrapper). Only rows that start
            // within the message are read in full.
            //
            // READCOMMITTEDLOCK: if the database uses READ_COMMITTED_SNAPSHOT, a plain read would skip a row whose
            // insert hasn't committed yet and return a later one, sending records out of order. With the hint the
            // read waits for that insert instead.
            var sql = $@"
                WITH [Waiting] AS (
                    SELECT TOP (@MaxCount) [Id], CAST(DATALENGTH([Body]) AS BIGINT) + 1 AS [Bytes]
                    FROM [dbo].[{key.TableName}] WITH (READCOMMITTEDLOCK)
                    ORDER BY [Id]
                ), [Offsets] AS (
                    SELECT [Id], SUM([Bytes]) OVER (ORDER BY [Id] ROWS UNBOUNDED PRECEDING) - [Bytes] AS [StartsAt]
                    FROM [Waiting]
                )
                SELECT [Row].[Id], [Row].[Body], DATEDIFF_BIG(millisecond, [Row].[EnqueuedAt], SYSUTCDATETIME()) AS [AgeMilliseconds]
                FROM [Offsets]
                INNER JOIN [dbo].[{key.TableName}] AS [Row] WITH (READCOMMITTEDLOCK) ON [Row].[Id] = [Offsets].[Id]
                WHERE [Offsets].[StartsAt] = 0 OR @WrapperOverheadBytes + [Offsets].[StartsAt] < @MaxMessageBytes
                ORDER BY [Row].[Id];";

            try
            {
                var rows = await connection.QueryAsync<(long Id, byte[] Body, long AgeMilliseconds)>(
                    sql,
                    new { MaxCount = maxCount, MaxMessageBytes = maxMessageBytes, CombinedMessage.WrapperOverheadBytes },
                    commandTimeout: CommandTimeoutSeconds);
                return rows.Select(r => new OutboxRow(r.Id, r.Body, r.AgeMilliseconds)).ToList();
            }
            catch (SqlException ex) when (ex.Number == InvalidObjectNameError)
            {
                return Array.Empty<OutboxRow>();
            }
        }

        public async Task<long?> GetLastIdAsync(OutboxStreamKey key)
        {
            await using var connection = await OpenAsync();

            try
            {
                return await connection.ExecuteScalarAsync<long?>($"SELECT MAX([Id]) FROM [dbo].[{key.TableName}];", commandTimeout: CommandTimeoutSeconds);
            }
            catch (SqlException ex) when (ex.Number == InvalidObjectNameError)
            {
                return null;
            }
        }

        // Checks at start-up that the database can be reached and the login can create and drop tables, which
        // EnqueueAsync and the drain need. Throws if not.
        public async Task CheckAsync()
        {
            await using var connection = await OpenAsync();

            var table = $"EventHubOutboxProbe_{Guid.NewGuid():N}";
            await connection.ExecuteAsync(
                $"CREATE TABLE [dbo].[{table}] ([Id] INT NOT NULL); DROP TABLE [dbo].[{table}];",
                commandTimeout: CommandTimeoutSeconds);
        }

        public async Task DeleteAsync(OutboxStreamKey key, IReadOnlyCollection<long> ids)
        {
            if (ids.Count == 0)
            {
                return;
            }

            await using var connection = await OpenAsync();

            // Dapper expands @Ids into one parameter per id; a chunk holds at most AzureEventHubConstants.MaxBatchSize
            // (1000) ids, below SQL Server's 2100-parameter limit.
            var sql = $"DELETE FROM [dbo].[{key.TableName}] WHERE [Id] IN @Ids;";

            try
            {
                await connection.ExecuteAsync(sql, new { Ids = ids }, commandTimeout: CommandTimeoutSeconds);
            }
            catch (SqlException ex) when (ex.Number == InvalidObjectNameError)
            {
                // Dropped meanwhile (stream removed or archived) - nothing left to delete.
            }
        }

        public async Task<bool> DropAsync(OutboxStreamKey key)
        {
            await using var connection = await OpenAsync();

            return await connection.ExecuteScalarAsync<bool>(
                $@"IF OBJECT_ID(N'[dbo].[{key.TableName}]', N'U') IS NULL
                       SELECT CAST(0 AS BIT);
                   ELSE
                   BEGIN
                       DROP TABLE [dbo].[{key.TableName}];
                       SELECT CAST(1 AS BIT);
                   END",
                commandTimeout: CommandTimeoutSeconds);
        }

        public async Task<bool> DropIfEmptyAsync(OutboxStreamKey key)
        {
            await using var connection = await OpenAsync();

            // The exclusive table lock, held to the end of the transaction, makes an insert that comes in meanwhile
            // wait; once the table is gone that insert fails with "invalid object name" and EnqueueAsync re-creates
            // the table and inserts again, so no record is dropped with it.
            return await connection.ExecuteScalarAsync<bool>(
                $@"SET XACT_ABORT ON;
                   BEGIN TRANSACTION;
                   IF OBJECT_ID(N'[dbo].[{key.TableName}]', N'U') IS NULL
                   BEGIN
                       COMMIT;
                       SELECT CAST(0 AS BIT);
                   END
                   ELSE IF EXISTS (SELECT 1 FROM [dbo].[{key.TableName}] WITH (TABLOCKX, HOLDLOCK))
                   BEGIN
                       COMMIT;
                       SELECT CAST(0 AS BIT);
                   END
                   ELSE
                   BEGIN
                       DROP TABLE [dbo].[{key.TableName}];
                       COMMIT;
                       SELECT CAST(1 AS BIT);
                   END",
                commandTimeout: CommandTimeoutSeconds);
        }

        public async Task<IAsyncDisposable> TryAcquireDrainLockAsync(OutboxStreamKey key, int timeoutMilliseconds)
        {
            if (timeoutMilliseconds == 0 && !await IsLockFreeAsync(key))
            {
                // Held by another pod: no need to open (and log in on) a dedicated connection just to be refused.
                return null;
            }

            var connection = await OpenAsync(_lockConnectionString);

            try
            {
                using var command = new SqlCommand("sp_getapplock", connection)
                {
                    CommandType = CommandType.StoredProcedure,

                    // Well past the lock timeout, so a lock that isn't released in time shows up as sp_getapplock's
                    // own -1 result rather than as a client-side command timeout.
                    CommandTimeout = timeoutMilliseconds / 1000 + CommandTimeoutSeconds,
                };
                command.Parameters.Add(new SqlParameter("@Resource", SqlDbType.NVarChar, 255) { Value = key.LockResource });
                command.Parameters.Add(new SqlParameter("@LockMode", SqlDbType.NVarChar, 32) { Value = "Exclusive" });
                command.Parameters.Add(new SqlParameter("@LockOwner", SqlDbType.NVarChar, 32) { Value = "Session" });
                command.Parameters.Add(new SqlParameter("@LockTimeout", SqlDbType.Int) { Value = timeoutMilliseconds });
                command.Parameters.Add(new SqlParameter("@Result", SqlDbType.Int) { Direction = ParameterDirection.ReturnValue });

                await command.ExecuteNonQueryAsync();

                if ((int)command.Parameters["@Result"].Value < 0)
                {
                    await connection.DisposeAsync();
                    return null;
                }

                return new SessionLock(connection, key.LockResource);
            }
            catch
            {
                await connection.DisposeAsync();
                throw;
            }
        }

        // A cheap check on a pooled connection; the lock can still be taken by someone else right after.
        private async Task<bool> IsLockFreeAsync(OutboxStreamKey key)
        {
            await using var connection = await OpenAsync();

            return await connection.ExecuteScalarAsync<int>(
                "SELECT APPLOCK_TEST('public', @Resource, 'Exclusive', 'Session');",
                new { Resource = key.LockResource },
                commandTimeout: CommandTimeoutSeconds) == 1;
        }

        private Task<SqlConnection> OpenAsync() => OpenAsync(_connectionString);

        private static async Task<SqlConnection> OpenAsync(string connectionString)
        {
            var connection = new SqlConnection(connectionString);
            try
            {
                await connection.OpenAsync();
                return connection;
            }
            catch
            {
                await connection.DisposeAsync();
                throw;
            }
        }

        // Holds the connection whose session owns the app lock. The lock is released explicitly; if the pod dies
        // instead, SQL Server releases it when the session ends.
        private sealed class SessionLock : IAsyncDisposable
        {
            private readonly SqlConnection _connection;
            private readonly string _resource;

            public SessionLock(SqlConnection connection, string resource)
            {
                _connection = connection;
                _resource = resource;
            }

            public async ValueTask DisposeAsync()
            {
                try
                {
                    using var command = new SqlCommand("sp_releaseapplock", _connection) { CommandType = CommandType.StoredProcedure };
                    command.Parameters.Add(new SqlParameter("@Resource", SqlDbType.NVarChar, 255) { Value = _resource });
                    command.Parameters.Add(new SqlParameter("@LockOwner", SqlDbType.NVarChar, 32) { Value = "Session" });
                    await command.ExecuteNonQueryAsync();
                }
                catch
                {
                    // Closing the connection below ends the session, which releases the lock anyway.
                }
                finally
                {
                    await _connection.DisposeAsync();
                }
            }
        }
    }
}
