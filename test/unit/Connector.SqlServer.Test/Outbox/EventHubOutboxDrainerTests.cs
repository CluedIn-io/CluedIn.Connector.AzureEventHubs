using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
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

        private readonly OutboxStreamKey _stream = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());

        public EventHubOutboxDrainerTests()
        {
            _store = new InMemoryOutboxStore(() => _now);
            _sut = CreateDrainer();

            // Unless a test says otherwise, a table whose configuration isn't cached belongs to a deleted stream.
            _configurationProvider.Setup(p => p.GetConfigurationAsync(It.IsAny<OutboxStreamKey>())).ReturnsAsync(OutboxConfigurationLookup.StreamDeleted);
        }

        private EventHubOutboxDrainer CreateDrainer(int maxConcurrentDrains = EventHubOutboxDrainer.DefaultMaxConcurrentDrains) =>
            new(NullLogger.Instance, _store, _configurationProvider.Object, _sender, () => _now, maxConcurrentDrains);

        private static AzureEventHubConnectorJobData Configuration(int batchSize = 500, int maxMessageSizeKb = 800, int flushIntervalSeconds = 30, string hub = "esb-event") => new(new Dictionary<string, object>
        {
            { AzureEventHubConstants.KeyName.ConnectionString, "Endpoint=sb://example.servicebus.windows.net/" },
            { AzureEventHubConstants.KeyName.Name, hub },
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
            _configurationProvider.Setup(p => p.GetConfigurationAsync(_stream)).ReturnsAsync(OutboxConfigurationLookup.Found(Configuration(batchSize: 2, flushIntervalSeconds: 3600)));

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
            var streamB = new OutboxStreamKey(_stream.OrganizationId, Guid.NewGuid(), _stream.ProviderDefinitionId);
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
            _configurationProvider.Setup(p => p.GetConfigurationAsync(_stream)).ReturnsAsync(OutboxConfigurationLookup.Found(Configuration(batchSize: 50)));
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
            _configurationProvider.Setup(p => p.GetConfigurationAsync(_stream)).ReturnsAsync(OutboxConfigurationLookup.Found(Configuration(batchSize: 5)));

            await PollAsync(restartedPod);

            Assert.Equal(new[] { 5 }, _sender.MessageCounts);
        }

        [Fact]
        public async Task StreamThatNoLongerExists_HasItsTableDropped()
        {
            await _store.EnqueueAsync(_stream, Record("orphan"));
            _configurationProvider.Setup(p => p.GetConfigurationAsync(_stream)).ReturnsAsync(OutboxConfigurationLookup.StreamDeleted);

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
        public async Task Archive_SendsWhatIsWaitingWithoutWaiting_ThenDropsTheTable()
        {
            await EnqueueAsync(_stream, Configuration(batchSize: 500), 3);
            _configurationProvider.Setup(p => p.GetConfigurationAsync(_stream)).ReturnsAsync(OutboxConfigurationLookup.Found(Configuration(batchSize: 500)));

            await _sut.ArchiveAsync(_stream.OrganizationId, _stream.StreamId);

            Assert.Equal(new[] { 3 }, _sender.MessageCounts);
            Assert.False(_store.TableExists(_stream));
        }

        [Fact]
        public async Task Archive_WhenTheEventHubIsDown_KeepsTheRecordsForTheBackgroundDrain()
        {
            await EnqueueAsync(_stream, Configuration(batchSize: 500), 3);
            _configurationProvider.Setup(p => p.GetConfigurationAsync(_stream)).ReturnsAsync(OutboxConfigurationLookup.Found(Configuration(batchSize: 500)));
            _sender.OnSend = _ => throw new EventHubsException(true, "esb-event", "down", EventHubsException.FailureReason.ServiceCommunicationProblem);

            await _sut.ArchiveAsync(_stream.OrganizationId, _stream.StreamId);

            Assert.Equal(3, _store.RowCount(_stream));

            _sender.OnSend = _ => Task.CompletedTask;
            _now = _now.AddSeconds(31);
            await PollAsync();

            Assert.Equal(new[] { 3 }, _sender.MessageCounts);
        }

        [Fact]
        public async Task Archive_WhenTheConfigurationCantBeLookedUp_KeepsTheRecordsAndDoesNotThrow()
        {
            await EnqueueAsync(_stream, Configuration(batchSize: 500), 3);
            _configurationProvider.Setup(p => p.GetConfigurationAsync(_stream)).ThrowsAsync(new TimeoutException());

            await _sut.ArchiveAsync(_stream.OrganizationId, _stream.StreamId);

            Assert.Equal(3, _store.RowCount(_stream));
        }

        [Fact]
        public async Task Archive_WhenARecordArrivesAfterTheLastRead_KeepsTheTable()
        {
            await EnqueueAsync(_stream, Configuration(batchSize: 500), 3);
            _configurationProvider.Setup(p => p.GetConfigurationAsync(_stream)).ReturnsAsync(OutboxConfigurationLookup.Found(Configuration(batchSize: 500)));
            _store.BeforeDropIfEmpty = () => _store.EnqueueAsync(_stream, Record("late")).GetAwaiter().GetResult();

            await _sut.ArchiveAsync(_stream.OrganizationId, _stream.StreamId);

            Assert.Equal(new[] { 3 }, _sender.MessageCounts);
            Assert.Equal(1, _store.RowCount(_stream));
        }

        [Fact]
        public async Task RecordsQueuedForAnEarlierExportTarget_GoToThatExportTarget()
        {
            // The stream was re-pointed from hub A to hub B while records for A were still waiting.
            var hubA = _stream;
            var hubB = _stream with { ProviderDefinitionId = Guid.NewGuid() };
            await EnqueueAsync(hubA, Configuration(hub: "hub-a"), 3, prefix: "a");
            await EnqueueAsync(hubB, Configuration(hub: "hub-b"), 2, prefix: "b");
            _configurationProvider.Setup(p => p.GetConfigurationAsync(hubA)).ReturnsAsync(OutboxConfigurationLookup.Found(Configuration(hub: "hub-a")));
            _configurationProvider.Setup(p => p.GetConfigurationAsync(hubB)).ReturnsAsync(OutboxConfigurationLookup.Found(Configuration(hub: "hub-b")));

            await _sut.ArchiveAsync(_stream.OrganizationId, _stream.StreamId);

            Assert.Equal(2, _sender.Sent.Count);
            Assert.Contains(_sender.Sent, s => s.Configuration.Name == "hub-a" && s.Message["messages"]!.All(m => ((string)m["id"]).StartsWith("a")));
            Assert.Contains(_sender.Sent, s => s.Configuration.Name == "hub-b" && s.Message["messages"]!.All(m => ((string)m["id"]).StartsWith("b")));
            Assert.False(_store.TableExists(hubA));
            Assert.False(_store.TableExists(hubB));
        }

        [Fact]
        public async Task Drop_RemovesEveryTableOfTheStreamWithoutSending()
        {
            var otherTarget = _stream with { ProviderDefinitionId = Guid.NewGuid() };
            var otherStream = _stream with { StreamId = Guid.NewGuid() };
            await EnqueueAsync(_stream, Configuration(batchSize: 500), 3);
            await EnqueueAsync(otherTarget, Configuration(batchSize: 500), 3);
            await EnqueueAsync(otherStream, Configuration(batchSize: 500), 3);

            await _sut.DropAsync(_stream.OrganizationId, _stream.StreamId);

            Assert.False(_store.TableExists(_stream));
            Assert.False(_store.TableExists(otherTarget));
            Assert.True(_store.TableExists(otherStream));
            Assert.Empty(_sender.Sent);
        }

        [Fact]
        public async Task AnEmptyTable_IsDroppedOnceItHasBeenIdleForTenMinutes_AndComesBackWithTheNextRecord()
        {
            var configuration = Configuration(batchSize: 10);
            _configurationProvider.Setup(p => p.GetConfigurationAsync(_stream)).ReturnsAsync(OutboxConfigurationLookup.Found(configuration));
            await EnqueueAsync(_stream, configuration, 10);
            await PollAsync();
            Assert.Equal(0, _store.RowCount(_stream));

            await PollAsync();
            _now = _now.AddMinutes(9);
            await PollAsync();
            Assert.True(_store.TableExists(_stream));

            _now = _now.AddMinutes(1);
            await PollAsync();
            Assert.False(_store.TableExists(_stream));

            await EnqueueAsync(_stream, configuration, 10, prefix: "again");
            await PollAsync();
            Assert.Equal(new[] { 10, 10 }, _sender.MessageCounts);
        }

        [Fact]
        public async Task ATableThatGetsRecordsAgain_IsNotDroppedAsIdle()
        {
            var configuration = Configuration(batchSize: 10);
            _configurationProvider.Setup(p => p.GetConfigurationAsync(_stream)).ReturnsAsync(OutboxConfigurationLookup.Found(configuration));
            await EnqueueAsync(_stream, configuration, 10);
            await PollAsync();
            await PollAsync();

            _now = _now.AddMinutes(9);
            await EnqueueAsync(_stream, configuration, 1, prefix: "late");
            await PollAsync();
            _now = _now.AddMinutes(1);
            await PollAsync();

            // Ten minutes after it first went empty, but it had a record in between.
            Assert.True(_store.TableExists(_stream));
            Assert.Equal(new[] { 10, 1 }, _sender.MessageCounts);
        }

        [Fact]
        public async Task TheRetryBackoff_StartsOverOnceAnotherPodHasSentTheRecords()
        {
            var configuration = Configuration(batchSize: 10);
            _configurationProvider.Setup(p => p.GetConfigurationAsync(_stream)).ReturnsAsync(OutboxConfigurationLookup.Found(configuration));
            await EnqueueAsync(_stream, configuration, 10);

            // Fails 5 times on this pod: the next attempt would wait 16s.
            _sender.OnSend = _ => throw new EventHubsException(true, "esb-event", "down", EventHubsException.FailureReason.ServiceCommunicationProblem);
            for (var i = 0; i < 5; i++)
            {
                await PollAsync();
                _now = _now.AddMinutes(1);
            }

            // Another pod sends them.
            _sender.OnSend = _ => Task.CompletedTask;
            await PollAsync(CreateDrainer());
            Assert.Equal(0, _store.RowCount(_stream));
            await PollAsync();

            // A single new failure here is a first attempt again: retried after 1s, not 32s.
            await EnqueueAsync(_stream, configuration, 10, prefix: "new");
            _sender.OnSend = _ => throw new EventHubsException(true, "esb-event", "blip", EventHubsException.FailureReason.ServiceCommunicationProblem);
            await PollAsync();
            _sender.OnSend = _ => Task.CompletedTask;
            _now = _now.AddSeconds(2);
            await PollAsync();

            Assert.Equal(0, _store.RowCount(_stream));
        }

        [Fact]
        public async Task Reads_AreCappedAtAboutOneMessage_NotTheWholeBatchSize()
        {
            // 1000 records of ~100 bytes with a 1 KB max message size: about 10 records per message.
            var configuration = Configuration(batchSize: 1000, maxMessageSizeKb: 1);
            await EnqueueAsync(_stream, configuration, 1000, padding: 80);
            _now = _now.AddSeconds(31);

            await PollAsync();

            Assert.Equal(Enumerable.Range(0, 1000).Select(i => $"r{i}"), _sender.AllRecordIds);
            Assert.All(_sender.Sent, s => Assert.True(s.Bytes <= 1000));
            Assert.InRange(_store.MaxRowsRead, 1, 11);
        }

        [Fact]
        public async Task TheLatestConfigurationFromStoreData_IsUsed()
        {
            await EnqueueAsync(_stream, Configuration(batchSize: 500), 5);
            await _sut.EnqueueAsync(_stream, Configuration(batchSize: 3), Record("r5"));

            await PollAsync();

            Assert.Equal(new[] { 3, 3 }, _sender.MessageCounts);
        }

        [Fact]
        public async Task AnExportTargetThatIsNotFound_KeepsItsRecords_UntilTheGracePeriodHasPassed()
        {
            await _store.EnqueueAsync(_stream, Record("r0"));
            _configurationProvider.Setup(p => p.GetConfigurationAsync(_stream)).ReturnsAsync(OutboxConfigurationLookup.TargetUnavailable);

            await PollAsync();
            _now = _now.AddMinutes(59);
            await PollAsync();

            Assert.Equal(1, _store.RowCount(_stream));

            _now = _now.AddMinutes(2);
            await PollAsync();

            Assert.False(_store.TableExists(_stream));
            Assert.Empty(_sender.Sent);
        }

        [Fact]
        public async Task AnExportTargetThatIsFoundAgain_GetsItsRecords()
        {
            await _store.EnqueueAsync(_stream, Record("r0"));
            _configurationProvider.Setup(p => p.GetConfigurationAsync(_stream)).ReturnsAsync(OutboxConfigurationLookup.TargetUnavailable);
            await PollAsync();

            _configurationProvider.Setup(p => p.GetConfigurationAsync(_stream)).ReturnsAsync(OutboxConfigurationLookup.Found(Configuration(flushIntervalSeconds: 1)));
            _now = _now.AddMinutes(30);
            await PollAsync();

            Assert.Equal(new[] { "r0" }, _sender.AllRecordIds);

            // The grace period starts over if it goes missing again.
            await _store.EnqueueAsync(_stream, Record("r1"));
            _configurationProvider.Setup(p => p.GetConfigurationAsync(_stream)).ReturnsAsync(OutboxConfigurationLookup.TargetUnavailable);
            _now = _now.AddMinutes(1);
            await PollAsync();
            _now = _now.AddMinutes(45);
            await PollAsync();

            Assert.Equal(1, _store.RowCount(_stream));
        }

        [Fact]
        public async Task Archive_OnlySendsWhatWasWaitingWhenItStarted()
        {
            // Other pods keep adding records as fast as the archive sends them.
            var configuration = Configuration(batchSize: 10);
            _configurationProvider.Setup(p => p.GetConfigurationAsync(_stream)).ReturnsAsync(OutboxConfigurationLookup.Found(configuration));
            await EnqueueAsync(_stream, configuration, 30);
            var arrivals = 0;
            _sender.OnSend = async _ =>
            {
                for (var i = 0; i < 10; i++)
                {
                    await _store.EnqueueAsync(_stream, Record($"new{arrivals++}"));
                }
            };

            var archive = _sut.ArchiveAsync(_stream.OrganizationId, _stream.StreamId);
            Assert.Same(archive, await Task.WhenAny(archive, Task.Delay(TimeSpan.FromSeconds(10))));

            Assert.Equal(Enumerable.Range(0, 30).Select(i => $"r{i}"), _sender.AllRecordIds);
            Assert.True(_store.TableExists(_stream));
            Assert.Equal(arrivals, _store.RowCount(_stream));
        }

        [Fact]
        public async Task Archive_GivesUpAfterTheTimeLimit_AndLeavesTheRestToTheBackgroundDrain()
        {
            var configuration = Configuration(batchSize: 10);
            _configurationProvider.Setup(p => p.GetConfigurationAsync(_stream)).ReturnsAsync(OutboxConfigurationLookup.Found(configuration));
            await EnqueueAsync(_stream, configuration, 100);

            // Each message takes 25s.
            _sender.OnSend = _ =>
            {
                _now = _now.AddSeconds(25);
                return Task.CompletedTask;
            };

            await _sut.ArchiveAsync(_stream.OrganizationId, _stream.StreamId);

            Assert.Equal(new[] { 10, 10, 10 }, _sender.MessageCounts);
            Assert.Equal(70, _store.RowCount(_stream));
        }

        [Fact]
        public async Task AMessageFullToTheExactByte_IsSentWithoutWaitingForTheInterval()
        {
            // 8 records of 120 bytes fill a 1 KB (1000-byte) message exactly, as the drain counts it: 32 bytes for
            // the wrapper + 8 * (120 + 1). More wait behind.
            var configuration = Configuration(batchSize: 1000, maxMessageSizeKb: 1);
            for (var i = 0; i < 12; i++)
            {
                var id = $"r{i}";
                await _sut.EnqueueAsync(_stream, configuration, Record(id, 120 - Record(id).Length));
            }

            await PollAsync();

            Assert.Equal(new[] { 8 }, _sender.MessageCounts);
            Assert.True(_sender.Sent.Single().Bytes <= 1000);
            Assert.Equal(4, _store.RowCount(_stream));
        }

        [Fact]
        public async Task ATableWhoseRecordsCantBeSent_IsBackedUp_UntilTheyAre()
        {
            var configuration = Configuration(batchSize: 10, flushIntervalSeconds: 30);
            _configurationProvider.Setup(p => p.GetConfigurationAsync(_stream)).ReturnsAsync(OutboxConfigurationLookup.Found(configuration));
            await EnqueueAsync(_stream, configuration, 10);
            _sender.OnSend = _ => throw new UnauthorizedAccessException("key rotated");

            await PollAsync();
            Assert.False(_sut.IsBackedUp(_stream, configuration));

            // No poll in between (waiting to retry): the age still counts.
            _now = _now.AddSeconds(30) + EventHubOutboxDrainer.BackedUpAfter - TimeSpan.FromSeconds(1);
            Assert.False(_sut.IsBackedUp(_stream, configuration));
            _now = _now.AddSeconds(2);
            Assert.True(_sut.IsBackedUp(_stream, configuration));

            _sender.OnSend = _ => Task.CompletedTask;
            await PollAsync();
            await PollAsync();

            Assert.Equal(0, _store.RowCount(_stream));
            Assert.False(_sut.IsBackedUp(_stream, configuration));
        }

        [Fact]
        public async Task Drop_WaitsForADrainInProgressOnAnotherPod()
        {
            await EnqueueAsync(_stream, Configuration(), 3);
            var otherPodsDrain = await _store.TryAcquireDrainLockAsync(_stream, 0);

            var drop = _sut.DropAsync(_stream.OrganizationId, _stream.StreamId);
            await Task.Delay(200);
            Assert.False(drop.IsCompleted);
            Assert.True(_store.TableExists(_stream));

            await otherPodsDrain.DisposeAsync();
            await drop;
            Assert.False(_store.TableExists(_stream));
        }

        [Fact]
        public async Task ATableDroppedByAnotherPodAndCreatedAgain_IsNotTreatedAsIdleSinceBefore()
        {
            var configuration = Configuration(batchSize: 10);
            _configurationProvider.Setup(p => p.GetConfigurationAsync(_stream)).ReturnsAsync(OutboxConfigurationLookup.Found(configuration));
            var otherPod = CreateDrainer();
            await EnqueueAsync(_stream, configuration, 10);
            await PollAsync();
            await PollAsync(); // seen empty

            // Another pod drops it; this pod notices it's gone.
            await otherPod.DropAsync(_stream.OrganizationId, _stream.StreamId);
            await PollAsync();

            // 20 minutes later a record re-creates it, and another pod sends it straight away.
            _now = _now.AddMinutes(20);
            await EnqueueAsync(_stream, configuration, 10, prefix: "again");
            await PollAsync(otherPod);

            await PollAsync();
            Assert.True(_store.TableExists(_stream));
        }

        [Fact]
        public async Task APodRunsAtMostItsLimitOfDrainsAtOnce()
        {
            var drainer = CreateDrainer(maxConcurrentDrains: 2);
            var configuration = Configuration(batchSize: 1);
            var running = 0;
            var mostAtOnce = 0;
            _sender.OnSend = async _ =>
            {
                var now = Interlocked.Increment(ref running);
                InterlockedMax(ref mostAtOnce, now);
                await Task.Delay(50);
                Interlocked.Decrement(ref running);
            };

            for (var i = 0; i < 6; i++)
            {
                await drainer.EnqueueAsync(_stream with { StreamId = Guid.NewGuid() }, configuration, Record($"r{i}"));
            }

            await PollAsync(drainer);

            Assert.Equal(6, _sender.Sent.Count);
            Assert.InRange(mostAtOnce, 1, 2);
        }

        private static void InterlockedMax(ref int target, int value)
        {
            int current;
            while ((current = Volatile.Read(ref target)) < value && Interlocked.CompareExchange(ref target, value, current) != current)
            {
            }
        }
    }
}
