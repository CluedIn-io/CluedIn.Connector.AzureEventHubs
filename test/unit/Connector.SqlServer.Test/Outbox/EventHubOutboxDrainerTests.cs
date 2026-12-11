using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Azure.Messaging.EventHubs;
using CluedIn.Connector.AzureEventHub.Outbox;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace CluedIn.Connector.AzureEventHub.Unit.Tests.Outbox
{
    public class EventHubOutboxDrainerTests
    {
        private DateTimeOffset _now = new(2026, 12, 11, 9, 0, 0, TimeSpan.Zero);
        private readonly InMemoryOutboxStore _store;
        private readonly RecordingSender _sender = new();
        private readonly Mock<IOutboxStreamConfigurationProvider> _configurationProvider = new();
        private readonly EventHubOutboxDrainer _sut;

        private readonly OutboxStreamKey _stream = new(Guid.NewGuid(), Guid.NewGuid());

        public EventHubOutboxDrainerTests()
        {
            _store = new InMemoryOutboxStore(() => _now);
            _sut = CreateDrainer();
        }

        private EventHubOutboxDrainer CreateDrainer() =>
            new(NullLogger.Instance, _store, _configurationProvider.Object, _sender, () => _now);

        private static AzureEventHubConnectorJobData Configuration(int batchSize = 500, int maxMessageSizeKb = 800, int flushIntervalSeconds = 30) => new(new Dictionary<string, object>
        {
            { AzureEventHubConstants.KeyName.ConnectionString, "Endpoint=sb://example.servicebus.windows.net/" },
            { AzureEventHubConstants.KeyName.Name, "esb-event" },
            { AzureEventHubConstants.KeyName.CombineMessages, true },
            { AzureEventHubConstants.KeyName.BatchSize, batchSize },
            { AzureEventHubConstants.KeyName.MaxMessageSizeKb, maxMessageSizeKb },
            { AzureEventHubConstants.KeyName.FlushIntervalSeconds, flushIntervalSeconds },
        });

        private static byte[] Record(string id, int padding = 0) =>
            Encoding.UTF8.GetBytes($"{{\"id\":\"{id}\",\"pad\":\"{new string('x', padding)}\"}}");

        private async Task EnqueueAsync(OutboxStreamKey key, AzureEventHubConnectorJobData configuration, int count, string prefix = "r", int padding = 0)
        {
            for (var i = 0; i < count; i++)
            {
                await _sut.EnqueueAsync(key, configuration, Record($"{prefix}{i}", padding));
            }
        }

        private async Task PollAsync(EventHubOutboxDrainer drainer = null)
        {
            await Task.WhenAll(await (drainer ?? _sut).PollOnceAsync());
        }

        [Fact]
        public async Task BurstOf2000_WithBatchSize500_SendsFourMessagesOf500()
        {
            await EnqueueAsync(_stream, Configuration(batchSize: 500), 2000);

            await PollAsync();

            Assert.Equal(new[] { 500, 500, 500, 500 }, _sender.MessageCounts);
            Assert.Equal(Enumerable.Range(0, 2000).Select(i => $"r{i}"), _sender.AllRecordIds);
            Assert.Equal(0, _store.RowCount(_stream));
        }

        [Fact]
        public async Task FullBatches_GoStraightAway_ButTheRemainderWaitsForTheFlushInterval()
        {
            await EnqueueAsync(_stream, Configuration(batchSize: 500), 1200);

            await PollAsync();

            Assert.Equal(new[] { 500, 500 }, _sender.MessageCounts);
            Assert.Equal(200, _store.RowCount(_stream));

            _now = _now.AddSeconds(30);
            await PollAsync();

            Assert.Equal(new[] { 500, 500, 200 }, _sender.MessageCounts);
            Assert.Equal(Enumerable.Range(0, 1200).Select(i => $"r{i}"), _sender.AllRecordIds);
            Assert.Equal(0, _store.RowCount(_stream));
        }

        [Fact]
        public async Task LowVolume_IsSentOnceTheOldestRecordReachesTheFlushInterval()
        {
            var configuration = Configuration(batchSize: 500, flushIntervalSeconds: 30);
            await EnqueueAsync(_stream, configuration, 2);
            _now = _now.AddSeconds(20);
            await _sut.EnqueueAsync(_stream, configuration, Record("late"));

            await PollAsync();
            Assert.Empty(_sender.Sent);

            _now = _now.AddSeconds(9);
            await PollAsync();
            Assert.Empty(_sender.Sent);

            // 30s after the FIRST record, everything waiting goes, including the record that has only waited 10s.
            _now = _now.AddSeconds(1);
            await PollAsync();
            Assert.Equal(new[] { 3 }, _sender.MessageCounts);
            Assert.Equal(new[] { "r0", "r1", "late" }, _sender.AllRecordIds);
        }

        [Fact]
        public async Task QuietStream_IsNotReadWhileNothingIsDue()
        {
            await EnqueueAsync(_stream, Configuration(batchSize: 500), 10);

            for (var i = 0; i < 5; i++)
            {
                await PollAsync();
            }

            Assert.Equal(0, _store.ReadCount);
        }

        [Fact]
        public async Task MessagesAreSentEarlyWhenTheyReachTheMaxMessageSize()
        {
            // ~1 KB records, 10 KB messages: about 9 records per message, far below the batch size of 500.
            var configuration = Configuration(batchSize: 500, maxMessageSizeKb: 10);
            await EnqueueAsync(_stream, configuration, 600, padding: 1000);

            await PollAsync();

            Assert.True(_sender.Sent.Count > 50);
            Assert.All(_sender.Sent, s => Assert.True(s.Bytes <= 10_000, $"Message of {s.Bytes} bytes exceeds the max"));
            Assert.All(_sender.MessageCounts.Take(_sender.Sent.Count - 1), count => Assert.Equal(_sender.MessageCounts[0], count));

            // 600 records doesn't divide evenly: the last partial message waits for more records or the interval.
            var sentSoFar = _sender.AllRecordIds.Count;
            Assert.Equal(600 - sentSoFar, _store.RowCount(_stream));

            _now = _now.AddSeconds(30);
            await PollAsync();

            Assert.Equal(Enumerable.Range(0, 600).Select(i => $"r{i}"), _sender.AllRecordIds);
            Assert.Equal(0, _store.RowCount(_stream));
        }

        [Fact]
        public async Task RecordsFillingAMessageBySize_AreSentBeforeTheBatchSizeOrIntervalIsReached()
        {
            // 20 records of ~1 KB with a 10 KB max: two full messages by size, far below the batch size of 500.
            var configuration = Configuration(batchSize: 500, maxMessageSizeKb: 10, flushIntervalSeconds: 3600);
            await EnqueueAsync(_stream, configuration, 20, padding: 1000);

            await PollAsync();

            Assert.NotEmpty(_sender.Sent);
            Assert.All(_sender.Sent, s => Assert.True(s.Bytes <= 10_000));
            // The partial message at the end still waits for more records or the interval.
            Assert.True(_store.RowCount(_stream) > 0);
            Assert.Equal(20, _sender.AllRecordIds.Count + _store.RowCount(_stream));
        }

        [Fact]
        public async Task ASingleRecordBiggerThanTheMaxMessageSize_IsSentWithoutWaitingForTheInterval()
        {
            var configuration = Configuration(batchSize: 500, maxMessageSizeKb: 1, flushIntervalSeconds: 3600);
            await _sut.EnqueueAsync(_stream, configuration, Record("big", padding: 2000));

            await PollAsync();

            Assert.Equal(new[] { "big" }, _sender.AllRecordIds);
        }

        [Fact]
        public async Task AConfigurationFromStoreData_ExpiresSoChangesMadeOnOtherPodsArePickedUp()
        {
            // This pod saw StoreData with batch size 500; the stream was then changed to batch size 2 and
            // its records are now handled by another pod.
            await _sut.EnqueueAsync(_stream, Configuration(batchSize: 500, flushIntervalSeconds: 3600), Record("r0"));
            await _store.EnqueueAsync(_stream, Record("r1"));
            _configurationProvider.Setup(p => p.GetConfigurationAsync(_stream)).ReturnsAsync(Configuration(batchSize: 2, flushIntervalSeconds: 3600));

            await PollAsync();
            Assert.Empty(_sender.Sent);

            _now = _now.AddMinutes(1);
            await PollAsync();

            Assert.Equal(new[] { 2 }, _sender.MessageCounts);
        }

        [Fact]
        public async Task ThreeChangesToOneEntity_AreThreeRecordsInOrder()
        {
            var configuration = Configuration(batchSize: 3);
            await _sut.EnqueueAsync(_stream, configuration, Encoding.UTF8.GetBytes("{\"id\":\"e1\",\"VersionChangeType\":\"Added\"}"));
            await _sut.EnqueueAsync(_stream, configuration, Encoding.UTF8.GetBytes("{\"id\":\"e1\",\"VersionChangeType\":\"Changed\"}"));
            await _sut.EnqueueAsync(_stream, configuration, Encoding.UTF8.GetBytes("{\"id\":\"e1\",\"VersionChangeType\":\"Removed\"}"));

            await PollAsync();

            var message = Assert.Single(_sender.Sent).Message;
            Assert.Equal(3, (int)message["count"]);
            Assert.Equal(new[] { "Added", "Changed", "Removed" }, message["messages"]!.Select(m => (string)m["VersionChangeType"]));
        }

        [Fact]
        public async Task StreamsSharingAnExportTarget_AreNeverMixedInOneMessage()
        {
            var streamB = new OutboxStreamKey(_stream.OrganizationId, Guid.NewGuid());
            var configuration = Configuration(batchSize: 4);

            for (var i = 0; i < 4; i++)
            {
                await _sut.EnqueueAsync(_stream, configuration, Record($"a{i}"));
                await _sut.EnqueueAsync(streamB, configuration, Record($"b{i}"));
            }

            await PollAsync();

            Assert.Equal(2, _sender.Sent.Count);
            Assert.Contains(_sender.Sent, s => s.Message["messages"]!.All(m => ((string)m["id"]).StartsWith("a")));
            Assert.Contains(_sender.Sent, s => s.Message["messages"]!.All(m => ((string)m["id"]).StartsWith("b")));
        }

        [Fact]
        public async Task TwoPodsDrainingTogether_NeverSendARowTwice()
        {
            // Two drainers (two pods) sharing one store, hence one lock per stream.
            var otherPod = CreateDrainer();
            _configurationProvider.Setup(p => p.GetConfigurationAsync(_stream)).ReturnsAsync(Configuration(batchSize: 50));
            await EnqueueAsync(_stream, Configuration(batchSize: 50), 5000);
            _sender.OnSend = _ => Task.Delay(1);

            await Task.WhenAll(PollAsync(), PollAsync(otherPod), PollAsync(), PollAsync(otherPod));
            while (_store.RowCount(_stream) > 0)
            {
                await Task.WhenAll(PollAsync(), PollAsync(otherPod));
            }

            Assert.Equal(Enumerable.Range(0, 5000).Select(i => $"r{i}"), _sender.AllRecordIds);
        }

        [Fact]
        public async Task FailedSend_KeepsTheRecords_AndRetriesAfterABackoff()
        {
            await EnqueueAsync(_stream, Configuration(batchSize: 10), 10);
            _sender.OnSend = _ => throw new EventHubsException(true, "esb-event", "boom", EventHubsException.FailureReason.ServiceCommunicationProblem);

            await PollAsync();
            Assert.Equal(10, _store.RowCount(_stream));

            _sender.OnSend = _ => Task.CompletedTask;

            // Still backing off.
            await PollAsync();
            Assert.Empty(_sender.Sent);

            _now = _now.AddSeconds(2);
            await PollAsync();
            Assert.Equal(new[] { 10 }, _sender.MessageCounts);
            Assert.Equal(0, _store.RowCount(_stream));
        }

        [Fact]
        public async Task FailureMidDrain_ResendsOnlyWhatWasNotDeleted()
        {
            await EnqueueAsync(_stream, Configuration(batchSize: 10), 30);
            var sends = 0;
            _sender.OnSend = _ => ++sends == 2 ? throw new InvalidOperationException("connection lost") : Task.CompletedTask;

            await PollAsync();
            Assert.Equal(new[] { 10 }, _sender.MessageCounts);
            Assert.Equal(20, _store.RowCount(_stream));

            _now = _now.AddSeconds(2);
            await PollAsync();

            Assert.Equal(new[] { 10, 10, 10 }, _sender.MessageCounts);
            Assert.Equal(Enumerable.Range(0, 30).Select(i => $"r{i}"), _sender.AllRecordIds);
        }

        [Fact]
        public async Task MessageTooBigForTheEventHub_IsSplitInHalves_InOrder()
        {
            await EnqueueAsync(_stream, Configuration(batchSize: 8), 8);
            _sender.OnSend = e => e.Body.Length > 100
                ? throw new EventHubsException(false, "esb-event", "too big", EventHubsException.FailureReason.MessageSizeExceeded)
                : Task.CompletedTask;

            await PollAsync();

            Assert.All(_sender.Sent, s => Assert.True(s.Bytes <= 100));
            Assert.Equal(Enumerable.Range(0, 8).Select(i => $"r{i}"), _sender.AllRecordIds);
            Assert.Equal(0, _store.RowCount(_stream));
        }

        [Fact]
        public async Task SingleRecordTooBigForTheEventHub_IsDiscardedInsteadOfBlockingTheStream()
        {
            var configuration = Configuration(batchSize: 3);
            await _sut.EnqueueAsync(_stream, configuration, Record("r0"));
            await _sut.EnqueueAsync(_stream, configuration, Record("huge", padding: 500));
            await _sut.EnqueueAsync(_stream, configuration, Record("r2"));
            _sender.OnSend = e => e.Body.Length > 200
                ? throw new EventHubsException(false, "esb-event", "too big", EventHubsException.FailureReason.MessageSizeExceeded)
                : Task.CompletedTask;

            await PollAsync();

            Assert.Equal(new[] { "r0", "r2" }, _sender.AllRecordIds);
            Assert.Equal(0, _store.RowCount(_stream));
        }

        [Fact]
        public async Task AfterARestart_TheConfigurationIsLookedUpFromThePlatform()
        {
            await EnqueueAsync(_stream, Configuration(batchSize: 5), 5);
            var restartedPod = CreateDrainer();
            _configurationProvider.Setup(p => p.GetConfigurationAsync(_stream)).ReturnsAsync(Configuration(batchSize: 5));

            await PollAsync(restartedPod);

            Assert.Equal(new[] { 5 }, _sender.MessageCounts);
        }

        [Fact]
        public async Task StreamThatNoLongerExists_HasItsTableDropped()
        {
            await _store.EnqueueAsync(_stream, Record("orphan"));
            _configurationProvider.Setup(p => p.GetConfigurationAsync(_stream)).ReturnsAsync((AzureEventHubConnectorJobData)null);

            await PollAsync();

            Assert.False(_store.TableExists(_stream));
            Assert.Empty(_sender.Sent);
        }

        [Fact]
        public async Task ConfigurationLookupFailure_KeepsTheTable()
        {
            await _store.EnqueueAsync(_stream, Record("r0"));
            _configurationProvider.Setup(p => p.GetConfigurationAsync(_stream)).ThrowsAsync(new TimeoutException());

            await PollAsync();

            Assert.True(_store.TableExists(_stream));
            Assert.Equal(1, _store.RowCount(_stream));
        }

        [Fact]
        public async Task DrainAndDrop_SendsWhatIsWaitingWithoutWaiting_ThenDropsTheTable()
        {
            var configuration = Configuration(batchSize: 500);
            await EnqueueAsync(_stream, configuration, 3);

            await _sut.DrainAndDropAsync(_stream, configuration);

            Assert.Equal(new[] { 3 }, _sender.MessageCounts);
            Assert.False(_store.TableExists(_stream));
        }

        [Fact]
        public async Task Drop_RemovesTheTableWithoutSending()
        {
            await EnqueueAsync(_stream, Configuration(batchSize: 500), 3);

            await _sut.DropAsync(_stream);

            Assert.False(_store.TableExists(_stream));
            Assert.Empty(_sender.Sent);
        }

        [Fact]
        public async Task TheLatestConfigurationFromStoreData_IsUsed()
        {
            await EnqueueAsync(_stream, Configuration(batchSize: 500), 5);
            await _sut.EnqueueAsync(_stream, Configuration(batchSize: 3), Record("r5"));

            await PollAsync();

            Assert.Equal(new[] { 3, 3 }, _sender.MessageCounts);
        }
    }
}
