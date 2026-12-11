using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using CluedIn.Connector.AzureEventHub.Connector;
using CluedIn.Connector.AzureEventHub.Outbox;
using CluedIn.Connector.AzureEventHub.Services;
using CluedIn.Connector.AzureEventHub.Unit.Tests.Outbox;
using CluedIn.Core;
using CluedIn.Core.Connectors;
using CluedIn.Core.Data;
using CluedIn.Core.Data.Parts;
using CluedIn.Core.Processing;
using CluedIn.Core.Streams.Models;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;
using ExecutionContext = CluedIn.Core.ExecutionContext;

namespace CluedIn.Connector.AzureEventHub.Unit.Tests.Connector
{
    public class AzureEventHubConnectorOutboxTests
    {
        private readonly TestContext _context = new();
        private readonly Mock<IEventHubOutbox> _outbox = new();
        private readonly Mock<AzureEventHubConnector> _connector;
        private readonly Guid _streamId = Guid.NewGuid();
        private readonly Guid _providerDefinitionId = Guid.NewGuid();

        public AzureEventHubConnectorOutboxTests()
        {
            _connector = new Mock<AzureEventHubConnector>(Mock.Of<ILogger<AzureEventHubConnector>>(), Mock.Of<IClockService>()) { CallBase = true };
            _connector.Setup(c => c.GetAuthenticationDetails(It.IsAny<ExecutionContext>(), _providerDefinitionId))
                .ReturnsAsync(Mock.Of<IConnectorConnectionV2>(c => c.Authentication == new Dictionary<string, object>
                {
                    { AzureEventHubConstants.KeyName.ConnectionString, "Endpoint=sb://example.servicebus.windows.net/;SharedAccessKeyName=k;SharedAccessKey=v" },
                    { AzureEventHubConstants.KeyName.Name, "esb-event" },
                }));
            _connector.Object.Outbox = _outbox.Object;
            _connector.Object.Sender = _sender;
        }

        private readonly RecordingSender _sender = new();

        private IReadOnlyStreamModel Stream(bool combine) => Mock.Of<IReadOnlyStreamModel>(s =>
            s.Id == _streamId
            && s.ConnectorProviderDefinitionId == _providerDefinitionId
            && s.ContainerName == "esb"
            && s.ConnectorProperties == new Dictionary<string, object>
            {
                { AzureEventHubConstants.KeyName.CombineMessages, combine },
                { AzureEventHubConstants.KeyName.BatchSize, "500" },
                { AzureEventHubConstants.KeyName.FlushIntervalSeconds, "15" },
            });

        private static IReadOnlyConnectorEntityData Entity()
        {
            var entityData = new Mock<IReadOnlyConnectorEntityData>();
            entityData.Setup(x => x.EntityId).Returns(Guid.NewGuid());
            entityData.Setup(x => x.StreamMode).Returns(StreamMode.EventStream);
            entityData.Setup(x => x.ChangeType).Returns(VersionChangeType.Changed);
            entityData.Setup(x => x.Properties).Returns(Array.Empty<ConnectorPropertyData>());
            entityData.Setup(x => x.EntityCodes).Returns(Array.Empty<IEntityCode>());
            return entityData.Object;
        }

        [Fact]
        public async Task CombinedStream_StoreDataWritesToTheOutboxAndReturnsWithoutWaiting()
        {
            var result = await _connector.Object.StoreData(_context.Context, Stream(combine: true), Entity());

            Assert.Equal(SaveResultState.Success, result.State);
            _outbox.Verify(o => o.EnqueueAsync(
                new OutboxStreamKey(_context.Context.Organization.Id, _streamId, _providerDefinitionId),
                It.Is<AzureEventHubConnectorJobData>(c => c.CombineMessages && c.BatchSize == 500 && c.FlushIntervalSeconds == 15 && c.Name == "esb-event"),
                It.Is<byte[]>(body => body.Length > 0)), Times.Once);
        }

        [Fact]
        public async Task CombinedStream_WhoseRecordsAreBackedUp_RequeuesNewRecordsInsteadOfQueuingThem()
        {
            _outbox.Setup(o => o.IsBackedUp(new OutboxStreamKey(_context.Context.Organization.Id, _streamId, _providerDefinitionId), It.IsAny<AzureEventHubConnectorJobData>()))
                .Returns(true);

            var result = await _connector.Object.StoreData(_context.Context, Stream(combine: true), Entity());

            Assert.Equal(SaveResultState.ReQueue, result.State);
            _outbox.Verify(o => o.EnqueueAsync(It.IsAny<OutboxStreamKey>(), It.IsAny<AzureEventHubConnectorJobData>(), It.IsAny<byte[]>()), Times.Never);
        }

        [Fact]
        public async Task RetryUntilSuccessful_RetriesAfterEachFailure_AndStopsWhenCancelled()
        {
            var attempts = 0;
            var failures = new List<int>();

            Assert.True(await AzureEventHubConnectorComponent.RetryUntilSuccessfulAsync(
                () => ++attempts < 3 ? throw new TimeoutException() : Task.CompletedTask,
                TimeSpan.FromMilliseconds(1),
                (_, attempt) => failures.Add(attempt),
                default));
            Assert.Equal(new[] { 1, 2 }, failures);

            using var stopping = new System.Threading.CancellationTokenSource();
            var retrying = AzureEventHubConnectorComponent.RetryUntilSuccessfulAsync(() => throw new TimeoutException(), TimeSpan.FromMinutes(1), (_, _) => { }, stopping.Token);
            stopping.Cancel();
            Assert.False(await retrying);
        }

        [Fact]
        public async Task CombinedStream_OutboxFailure_RequeuesTheRecord()
        {
            _outbox.Setup(o => o.EnqueueAsync(It.IsAny<OutboxStreamKey>(), It.IsAny<AzureEventHubConnectorJobData>(), It.IsAny<byte[]>()))
                .ThrowsAsync(new TimeoutException("SQL timeout"));

            var result = await _connector.Object.StoreData(_context.Context, Stream(combine: true), Entity());

            Assert.Equal(SaveResultState.ReQueue, result.State);
        }

        [Fact]
        public async Task UncombinedStream_DoesNotUseTheOutbox()
        {
            // Uncombined records go to the in-memory buffer, whose StoreData only returns once the buffer has flushed
            // (to RecordingSender, not a real Event Hub) - not awaited here, all that matters is that the outbox
            // isn't touched.
            var storeData = _connector.Object.StoreData(_context.Context, Stream(combine: false), Entity());
            await Task.WhenAny(storeData, Task.Delay(500));

            _outbox.Verify(o => o.EnqueueAsync(It.IsAny<OutboxStreamKey>(), It.IsAny<AzureEventHubConnectorJobData>(), It.IsAny<byte[]>()), Times.Never);
        }

        [Fact]
        public async Task ArchivingTheContainerOfACombinedStream_ArchivesItsOutbox()
        {
            await _connector.Object.ArchiveContainer(_context.Context, Stream(combine: true));

            _outbox.Verify(o => o.ArchiveAsync(_context.Context.Organization.Id, _streamId), Times.Once);
        }

        [Fact]
        public async Task ArchivingTheContainerOfAnUncombinedStream_DoesNothing()
        {
            _connector.Setup(c => c.GetAuthenticationDetails(It.IsAny<ExecutionContext>(), It.IsAny<Guid>()))
                .ThrowsAsync(new InvalidOperationException("must not be called"));

            await _connector.Object.ArchiveContainer(_context.Context, Stream(combine: false));

            _outbox.VerifyNoOtherCalls();
        }

        [Fact]
        public async Task RemovingTheContainer_DropsTheOutbox()
        {
            await _connector.Object.RemoveContainer(_context.Context, Stream(combine: true));

            _outbox.Verify(o => o.DropAsync(_context.Context.Organization.Id, _streamId), Times.Once);
        }

        [Fact]
        public async Task RemovingTheContainer_DoesNotThrowWhenTheDropFails()
        {
            _outbox.Setup(o => o.DropAsync(It.IsAny<Guid>(), It.IsAny<Guid>())).ThrowsAsync(new TimeoutException("SQL timeout"));

            await _connector.Object.RemoveContainer(_context.Context, Stream(combine: true));
        }

        [Fact]
        public void RemoveStreamEventData_IsParsedIntoTheStreamsIds()
        {
            var organizationId = Guid.NewGuid();
            var streamId = Guid.NewGuid();

            Assert.True(AzureEventHubConnectorComponent.TryGetStreamKey($"{{\"AccountId\":\"{organizationId}\",\"StreamId\":\"{streamId}\"}}", out var parsedOrganizationId, out var parsedStreamId));
            Assert.Equal(organizationId, parsedOrganizationId);
            Assert.Equal(streamId, parsedStreamId);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("not json")]
        [InlineData("{\"AccountId\":\"x\"}")]
        [InlineData("{ not valid json")]
        [InlineData("{\"AccountId\":{\"nested\":1},\"StreamId\":[1]}")]
        public void UnexpectedRemoveStreamEventData_IsIgnored(string eventData)
        {
            Assert.False(AzureEventHubConnectorComponent.TryGetStreamKey(eventData, out _, out _));
        }

        [Fact]
        public void OutboxTableNames_RoundTrip()
        {
            var key = new OutboxStreamKey(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());

            Assert.True(OutboxStreamKey.TryParseTableName(key.TableName, out var parsed));
            Assert.Equal(key, parsed);
            Assert.True(key.TableName.Length <= 128);
            Assert.False(OutboxStreamKey.TryParseTableName($"EventHubOutbox_{key.OrganizationId:N}_{key.StreamId:N}", out _));
            Assert.False(OutboxStreamKey.TryParseTableName("Stream_" + key.StreamId, out _));
            Assert.False(OutboxStreamKey.TryParseTableName("EventHubOutbox_nope", out _));
        }
    }
}
