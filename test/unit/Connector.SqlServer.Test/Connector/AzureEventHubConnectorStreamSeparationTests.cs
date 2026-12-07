using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using CluedIn.Core.Connectors;
using CluedIn.Core.Data;
using CluedIn.Core.Data.Parts;
using CluedIn.Core.Streams.Models;
using Moq;
using Newtonsoft.Json.Linq;
using Xunit;

namespace CluedIn.Connector.AzureEventHub.Unit.Tests.Connector
{
    // Several streams can export to the same Event Hub export target. Their records must never share a flush
    // (and so never share a combined message), and each record must say which stream's target it came from.
    public class AzureEventHubConnectorStreamSeparationTests : AzureEventConnectorTestsBase
    {
        private static AzureEventHubConnectorJobData SharedTargetConfiguration() => new(new Dictionary<string, object>
        {
            { AzureEventHubConstants.KeyName.ConnectionString, "Endpoint=sb://example.servicebus.windows.net/" },
            { AzureEventHubConstants.KeyName.Name, "esb-event" },
            { AzureEventHubConstants.KeyName.CombineMessages, true },
            { AzureEventHubConstants.KeyName.BatchSize, 50 },
        });

        [Fact]
        public async Task StreamsSharingAnExportTarget_AreFlushedSeparately()
        {
            var streamA = new StreamBufferPartition(Guid.NewGuid(), SharedTargetConfiguration());
            var streamB = new StreamBufferPartition(Guid.NewGuid(), SharedTargetConfiguration());
            var flushes = new ConcurrentBag<(StreamBufferPartition Partition, string[] Items)>();

            // Not disposed: Buffer<T>.Dispose cancels the idle loop's Task.Delay and then awaits it, so it throws
            // TaskCanceledException while that loop is still running. The connector only disposes its buffer
            // from the finalizer.
            var buffer = new PartitionedBuffer<StreamBufferPartition, string>(2, 10_000, (partition, items) =>
            {
                flushes.Add((partition, items));
                return Task.CompletedTask;
            });

            // Interleaved, so a buffer shared by both streams would flush [a1, b1] and [a2, b2].
            await Task.WhenAll(
                buffer.Add(streamA, "a1"),
                buffer.Add(streamB, "b1"),
                buffer.Add(streamA, "a2"),
                buffer.Add(streamB, "b2"));

            Assert.Equal(2, flushes.Count);
            Assert.Equal(new[] { "a1", "a2" }, flushes.Single(f => f.Partition == streamA).Items);
            Assert.Equal(new[] { "b1", "b2" }, flushes.Single(f => f.Partition == streamB).Items);
        }

        [Fact]
        public void SameStreamAndSettings_MapToTheSamePartition()
        {
            // StoreData builds a new partition key for every record, so equality (not reference identity) is
            // what keeps a stream's records together in one buffer.
            var streamId = Guid.NewGuid();

            Assert.Equal(
                new StreamBufferPartition(streamId, SharedTargetConfiguration()),
                new StreamBufferPartition(streamId, SharedTargetConfiguration()));
        }

        [Fact]
        public void CreateEventData_IncludesTheStreamsTargetName()
        {
            var streamModel = new Mock<IReadOnlyStreamModel>();
            streamModel.Setup(x => x.ContainerName).Returns("PolarisLiveFeed1050");

            var entityData = new Mock<IReadOnlyConnectorEntityData>();
            entityData.Setup(x => x.StreamMode).Returns(StreamMode.EventStream);
            entityData.Setup(x => x.ChangeType).Returns(VersionChangeType.Changed);
            entityData.Setup(x => x.Properties).Returns(Array.Empty<ConnectorPropertyData>());
            entityData.Setup(x => x.EntityCodes).Returns(Array.Empty<IEntityCode>());

            var eventData = Sut.CreateEventData(streamModel.Object, entityData.Object);

            var body = JObject.Parse(Encoding.UTF8.GetString(eventData.Body.ToArray()));
            Assert.Equal("PolarisLiveFeed1050", (string)body["TargetName"]);
            Assert.Equal("Changed", (string)body["VersionChangeType"]);
            Assert.NotNull(body["Data"]);
        }
    }
}
