using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Azure.Messaging.EventHubs;
using Azure.Messaging.EventHubs.Consumer;
using CluedIn.Connector.AzureEventHub.Outbox;
using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Newtonsoft.Json.Linq;
using Xunit;

namespace CluedIn.Connector.AzureEventHub.Integration.Tests
{
    // Drains a real SQL Server outbox into a real Event Hub (or the Event Hubs emulator). See OutboxTestEnvironment
    // for where the SQL Server and Event Hub come from; a test is reported as skipped when one it needs isn't
    // available.
    public class OutboxDrainIntegrationTests
    {
        private static string SqlConnectionString => OutboxTestEnvironment.SqlConnectionString;
        private static string EventHubConnectionString => OutboxTestEnvironment.EventHubConnectionString;

        private readonly string _runId = Guid.NewGuid().ToString("N");

        private static AzureEventHubConnectorJobData Configuration(int batchSize, int flushIntervalSeconds = 1, int maxMessageSizeKb = 800)
        {
            var properties = EventHubsConnectionStringProperties.Parse(EventHubConnectionString);
            return new AzureEventHubConnectorJobData(new Dictionary<string, object>
            {
                // The producer client wants the hub name separately from a connection string without EntityPath.
                { AzureEventHubConstants.KeyName.ConnectionString, EventHubConnectionString.Replace($";EntityPath={properties.EventHubName}", string.Empty) },
                { AzureEventHubConstants.KeyName.Name, properties.EventHubName },
                { AzureEventHubConstants.KeyName.CombineMessages, true },
                { AzureEventHubConstants.KeyName.BatchSize, batchSize },
                { AzureEventHubConstants.KeyName.FlushIntervalSeconds, flushIntervalSeconds },
                { AzureEventHubConstants.KeyName.MaxMessageSizeKb, maxMessageSizeKb },
            });
        }

        private EventHubOutboxDrainer CreateDrainer(IEventHubOutboxStore store, AzureEventHubConnectorJobData configuration, OutboxStreamKey key, EventHubClientPool pool)
        {
            var provider = new Mock<IOutboxStreamConfigurationProvider>();
            provider.Setup(p => p.GetConfigurationAsync(key)).ReturnsAsync(OutboxConfigurationLookup.Found(configuration));
            return new EventHubOutboxDrainer(NullLogger.Instance, store, provider.Object, pool);
        }

        private byte[] Record(int i, string entityId = null) => Encoding.UTF8.GetBytes(
            $"{{\"run\":\"{_runId}\",\"seq\":{i},\"TimeStamp\":\"{DateTimeOffset.UtcNow:O}\",\"VersionChangeType\":\"Changed\",\"TargetName\":\"it\",\"Data\":{{\"Id\":\"{entityId ?? Guid.NewGuid().ToString()}\"}}}}");

        private static async Task<int> CountRowsAsync(OutboxStreamKey key)
        {
            await using var connection = new SqlConnection(SqlConnectionString);
            return await connection.ExecuteScalarAsync<int>($"SELECT COUNT(*) FROM [dbo].[{key.TableName}]");
        }

        private static async Task<List<string>> TablesLikeAsync(OutboxStreamKey key)
        {
            await using var connection = new SqlConnection(SqlConnectionString);
            return (await connection.QueryAsync<string>(
                "SELECT name FROM sys.tables WHERE name LIKE '%' + @StreamId + '%'", new { StreamId = key.StreamId.ToString("N") })).ToList();
        }

        // Reads every combined message of this test run from all partitions, until `expectedRecords` records
        // have arrived or the timeout passes.
        private async Task<List<JObject>> ReadMessagesAsync(DateTimeOffset since, int expectedRecords, TimeSpan timeout)
        {
            var messages = new List<JObject>();
            await using var consumer = new EventHubConsumerClient(EventHubConsumerClient.DefaultConsumerGroupName, EventHubConnectionString);
            using var cancellation = new CancellationTokenSource(timeout);

            try
            {
                var partitions = await consumer.GetPartitionIdsAsync(cancellation.Token);
                var received = 0;
                var readers = partitions.Select(async partition =>
                {
                    await foreach (var partitionEvent in consumer.ReadEventsFromPartitionAsync(partition, EventPosition.FromEnqueuedTime(since.AddSeconds(-5)), cancellation.Token))
                    {
                        var message = JObject.Parse(Encoding.UTF8.GetString(partitionEvent.Data.Body.ToArray()));
                        if (message["messages"] is not JArray records || records.Count == 0 || (string)records[0]["run"] != _runId)
                        {
                            continue;
                        }

                        lock (messages)
                        {
                            messages.Add(message);
                            received += records.Count;
                            if (received >= expectedRecords)
                            {
                                cancellation.Cancel();
                            }
                        }
                    }
                });
                await Task.WhenAll(readers);
            }
            catch (OperationCanceledException)
            {
            }

            return messages.OrderBy(m => (int)m["messages"]![0]!["seq"]).ToList();
        }

        [OutboxIntegrationFact(needsEventHub: true)]
        public async Task Burst_IsSentAsFullBatchesInOrder_ThenTheRemainderOnTheInterval_AndTheTableEndsEmpty()
        {
            var store = new SqlEventHubOutboxStore(SqlConnectionString);
            var key = new OutboxStreamKey(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
            var configuration = Configuration(batchSize: 500, flushIntervalSeconds: 20);
            var drainer = CreateDrainer(store, configuration, key, new EventHubClientPool());
            var since = DateTimeOffset.UtcNow;

            try
            {
                // Three changes to one entity are three records.
                var entityId = Guid.NewGuid().ToString();
                var firstEnqueuedAt = DateTime.UtcNow;
                for (var i = 0; i < 1200; i++)
                {
                    await drainer.EnqueueAsync(key, configuration, Record(i, i < 3 ? entityId : null));
                }

                await Task.WhenAll(await drainer.PollOnceAsync());
                var lastEnqueuedAt = DateTime.UtcNow;
                Assert.True(lastEnqueuedAt - firstEnqueuedAt < TimeSpan.FromSeconds(20), "Enqueueing took longer than the flush interval");
                Assert.Equal(200, await CountRowsAsync(key));

                // The remainder goes once the oldest waiting record (row 1000) is 20s old.
                await Task.WhenAll(await drainer.PollOnceAsync());
                Assert.Equal(200, await CountRowsAsync(key));
                await Task.Delay(lastEnqueuedAt.AddSeconds(21) - DateTime.UtcNow);
                await Task.WhenAll(await drainer.PollOnceAsync());
                Assert.Equal(0, await CountRowsAsync(key));

                // A plain table, no system versioning or history table.
                Assert.Equal(new[] { key.TableName }, await TablesLikeAsync(key));

                var messages = await ReadMessagesAsync(since, 1200, TimeSpan.FromSeconds(60));
                Assert.Equal(new[] { 500, 500, 200 }, messages.Select(m => (int)m["count"]));
                var records = messages.SelectMany(m => m["messages"]!).ToList();
                Assert.Equal(Enumerable.Range(0, 1200), records.Select(r => (int)r["seq"]));
                Assert.Equal(3, records.Count(r => (string)r["Data"]!["Id"] == entityId));
            }
            finally
            {
                await drainer.DropAsync(key.OrganizationId, key.StreamId);
            }

            Assert.Empty(await TablesLikeAsync(key));
        }

        [OutboxIntegrationFact(needsEventHub: true)]
        public async Task TwoPodsDrainingTheSameStream_SendEveryRowExactlyOnce()
        {
            var key = new OutboxStreamKey(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
            var configuration = Configuration(batchSize: 100, flushIntervalSeconds: 1, maxMessageSizeKb: 50);
            var podA = CreateDrainer(new SqlEventHubOutboxStore(SqlConnectionString), configuration, key, new EventHubClientPool());
            var podB = CreateDrainer(new SqlEventHubOutboxStore(SqlConnectionString), configuration, key, new EventHubClientPool());
            var since = DateTimeOffset.UtcNow;
            const int total = 3000;

            try
            {
                // Records keep arriving (through both pods) while both pods drain.
                using var stop = new CancellationTokenSource();
                var drainA = podA.RunAsync(TimeSpan.FromMilliseconds(200), stop.Token);
                var drainB = podB.RunAsync(TimeSpan.FromMilliseconds(200), stop.Token);

                for (var i = 0; i < total; i++)
                {
                    await (i % 2 == 0 ? podA : podB).EnqueueAsync(key, configuration, Record(i));
                }

                var deadline = DateTime.UtcNow.AddSeconds(60);
                while (await CountRowsAsync(key) > 0 && DateTime.UtcNow < deadline)
                {
                    await Task.Delay(500);
                }

                stop.Cancel();
                await Task.WhenAll(drainA, drainB);

                var records = (await ReadMessagesAsync(since, total, TimeSpan.FromSeconds(60))).SelectMany(m => m["messages"]!).ToList();
                Assert.Equal(Enumerable.Range(0, total), records.Select(r => (int)r["seq"]));
            }
            finally
            {
                await podA.DropAsync(key.OrganizationId, key.StreamId);
            }
        }

        [OutboxIntegrationFact]
        public async Task SqlStore_ReadsAboutOneMessage_ListsAStreamsTablesPerTarget_AndOnlyDropsEmptyTables()
        {
            var store = new SqlEventHubOutboxStore(SqlConnectionString);
            var key = new OutboxStreamKey(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
            var otherTarget = key with { ProviderDefinitionId = Guid.NewGuid() };
            var otherStream = key with { StreamId = Guid.NewGuid() };

            try
            {
                // 50 records of 100 bytes (101 with the comma). With a 1024-byte message only rows starting before
                // byte 1024 - 32 are read: 10 of them (9 fit, plus the one that doesn't).
                for (var i = 0; i < 50; i++)
                {
                    await store.EnqueueAsync(key, Encoding.UTF8.GetBytes(i.ToString("D3") + new string('x', 97)));
                }

                var rows = await store.ReadAsync(key, 1000, 1024);
                Assert.Equal(10, rows.Count);
                Assert.Equal(Enumerable.Range(0, 10).Select(i => i.ToString("D3")), rows.Select(r => Encoding.UTF8.GetString(r.Body, 0, 3)));
                Assert.Equal(9, CombinedMessage.Chunk(rows, 1000, 1024, r => r.Body.Length).First().Count);

                // The count limit still applies, and a single row bigger than the message is still returned.
                Assert.Equal(4, (await store.ReadAsync(key, 4, 1024)).Count);
                Assert.Single(await store.ReadAsync(key, 1000, 50));

                await store.EnqueueAsync(otherTarget, new byte[] { 1 });
                await store.EnqueueAsync(otherStream, new byte[] { 1 });
                Assert.Equal(
                    new[] { key, otherTarget }.OrderBy(k => k.TableName),
                    (await store.ListAsync(key.OrganizationId, key.StreamId)).OrderBy(k => k.TableName));

                Assert.False(await store.DropIfEmptyAsync(key));
                Assert.Equal(50, await CountRowsAsync(key));

                await store.DeleteAsync(key, (await store.ReadAsync(key, 1000, int.MaxValue)).Select(r => r.Id).ToList());
                Assert.True(await store.DropIfEmptyAsync(key));
                Assert.False(await store.DropIfEmptyAsync(key));
                Assert.DoesNotContain(key.TableName, await TablesLikeAsync(key));

                // The next record re-creates it.
                await store.EnqueueAsync(key, new byte[] { 1 });
                Assert.Equal(1, await CountRowsAsync(key));
            }
            finally
            {
                Assert.True(await store.DropAsync(key));
                Assert.False(await store.DropAsync(key));
                await store.DropAsync(otherTarget);
                await store.DropAsync(otherStream);
            }
        }

        [OutboxIntegrationFact]
        public async Task SqlStore_ARecordEnqueuedWhileTheTableIsBeingDropped_IsKept()
        {
            var store = new SqlEventHubOutboxStore(SqlConnectionString);
            var key = new OutboxStreamKey(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());

            try
            {
                await store.EnqueueAsync(key, new byte[] { 1 });
                await store.DeleteAsync(key, (await store.ReadAsync(key, 10, int.MaxValue)).Select(r => r.Id).ToList());

                // Hold the same exclusive lock DropIfEmptyAsync takes, so the insert below queues up behind it, then
                // drop the table and release.
                await using var connection = new SqlConnection(SqlConnectionString);
                await connection.OpenAsync();
                await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
                await connection.ExecuteAsync($"SELECT COUNT(*) FROM [dbo].[{key.TableName}] WITH (TABLOCKX, HOLDLOCK);", transaction: transaction);

                var enqueue = store.EnqueueAsync(key, new byte[] { 2 });
                await Task.Delay(1000);
                Assert.False(enqueue.IsCompleted);

                await connection.ExecuteAsync($"DROP TABLE [dbo].[{key.TableName}];", transaction: transaction);
                await transaction.CommitAsync();
                await enqueue;

                var rows = await store.ReadAsync(key, 10, int.MaxValue);
                Assert.Equal(new byte[] { 2 }, Assert.Single(rows).Body);
            }
            finally
            {
                await store.DropAsync(key);
            }
        }

        [OutboxIntegrationFact]
        public async Task SqlStore_DrainLock_IsExclusiveAcrossConnections_AndTheStartupCheckAndLastIdWork()
        {
            var store = new SqlEventHubOutboxStore(SqlConnectionString);
            var otherPod = new SqlEventHubOutboxStore(SqlConnectionString);
            var key = new OutboxStreamKey(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());

            await store.CheckAsync();

            try
            {
                Assert.Null(await store.GetLastIdAsync(key));
                await store.EnqueueAsync(key, new byte[] { 1 });
                await store.EnqueueAsync(key, new byte[] { 2 });
                var ids = (await store.ReadAsync(key, 10, int.MaxValue)).Select(r => r.Id).ToList();
                Assert.Equal(ids.Max(), await store.GetLastIdAsync(key));

                await using (var held = await store.TryAcquireDrainLockAsync(key, 0))
                {
                    Assert.NotNull(held);

                    // Refused straight away (the APPLOCK_TEST pre-check), and also after waiting.
                    Assert.Null(await otherPod.TryAcquireDrainLockAsync(key, 0));
                    Assert.Null(await otherPod.TryAcquireDrainLockAsync(key, 500));
                }

                await using var afterRelease = await otherPod.TryAcquireDrainLockAsync(key, 0);
                Assert.NotNull(afterRelease);
            }
            finally
            {
                await store.DropAsync(key);
            }
        }
    }
}
