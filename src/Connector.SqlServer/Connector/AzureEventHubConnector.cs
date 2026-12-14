using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Azure.Messaging.EventHubs;
using Azure.Messaging.EventHubs.Producer;
using CluedIn.Connector.AzureEventHub.Outbox;
using CluedIn.Connector.AzureEventHub.Services;
using CluedIn.Core;
using CluedIn.Core.Connectors;
using CluedIn.Core.Processing;
using CluedIn.Core.Streams.Models;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using ExecutionContext = CluedIn.Core.ExecutionContext;

namespace CluedIn.Connector.AzureEventHub.Connector
{
    public class AzureEventHubConnector : ConnectorBaseV2
    {
        private readonly ILogger<AzureEventHubConnector> _logger;

        private readonly IClockService _clockService;

        // Streams that don't combine messages - and combined streams when no StreamCache connection string is
        // configured - go through this in-memory buffer. Combined streams normally go through the outbox instead.
        private readonly PartitionedBuffer<StreamBufferPartition, EventData> _buffer;

        private IEventHubSender _clients = EventHubClientPool.Shared;

        private IEventHubOutbox _outbox;

        public AzureEventHubConnector(ILogger<AzureEventHubConnector> logger, IClockService clockService)
            : base(AzureEventHubConstants.ProviderId)
        {
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _clockService = clockService;

            // Buffer<T>.Add blocks the caller (a RabbitMQ message handler) until its item is flushed, so the
            // number of concurrently in-flight adds is capped by RabbitMQ's prefetch count (default 50) - not by
            // this buffer. This value is the buffer's *ceiling*: it sizes Buffer<T>'s internal semaphores/arrays
            // once at construction and never grows past it, though Buffer<T>.AutoAdjustMaxSize can shrink the
            // effective per-flush trigger below it (and back up) at runtime under sustained low throughput - see
            // that method. The ceiling itself must stay at/below the prefetch count: if it could exceed it, the
            // buffer could never fill by count (no 51st concurrent caller could ever arrive) and every flush would
            // fall back to the 10s idle timeout, collapsing throughput. BatchSize (see Flush) only subdivides
            // what this buffer already collected. Combined streams avoid this cap altogether by writing to the
            // StreamCache outbox (see EventHubOutboxDrainer) rather than waiting on this buffer.
            _buffer = new PartitionedBuffer<StreamBufferPartition, EventData>(
                AzureEventHubConstants.DefaultFlushSize,
                AzureEventHubConstants.FlushTimeoutMilliseconds,
                Flush);

            _logger.LogInformation("[AzureEventHub] AzureEventHubConnector Initialized");
        }

        ~AzureEventHubConnector()
        {
            _buffer.Dispose();
        }

        // Settable for tests.
        internal IEventHubOutbox Outbox
        {
            get => _outbox;
            set => _outbox = value;
        }

        // Settable for tests, so the in-memory buffer doesn't try to reach a real Event Hub.
        internal IEventHubSender Sender
        {
            get => _clients;
            set => _clients = value;
        }

        // The outbox for combined streams, or null if the component hasn't registered one (no StreamCache
        // connection string configured).
        private IEventHubOutbox GetOutbox(ExecutionContext executionContext)
        {
            if (_outbox == null)
            {
                // Resolved lazily rather than injected, and looked up again until found: the component registers the
                // outbox in its Start(), which isn't guaranteed to run before this connector is first created.
                var container = executionContext.ApplicationContext.Container;
                if (container.Kernel.HasComponent(typeof(IEventHubOutbox)))
                {
                    _outbox = container.Resolve<IEventHubOutbox>();
                }
            }

            return _outbox;
        }

        private async Task Flush(StreamBufferPartition partition, EventData[] eventData)
        {
            var configuration = partition.Configuration;

            if (eventData == null || eventData.Length == 0)
            {
                return;
            }

            if (configuration.CombineMessages)
            {
                // Each chunk must be its own Event Hub batch. Collecting every chunk into one array and handing it
                // to a single SendAsync call would pack multiple already-near-the-cap combined messages into one
                // physical batch, which can exceed Event Hub's real per-batch size limit even though every
                // individual chunk stayed under the max message size.
                foreach (var chunk in Chunk(eventData, configuration.BatchSize, configuration.MaxMessageBytes))
                {
                    await _clients.SendAsync(configuration, new[] { CombineEventData(chunk) });
                }
            }
            else
            {
                await _clients.SendAsync(configuration, eventData);
            }
        }

        // Splits records into groups of at most batchSize whose combined message stays within maxMessageBytes,
        // see CombinedMessage.Chunk. In the in-memory buffer path a flush holds at most
        // AzureEventHubConstants.DefaultFlushSize records, so groups there are never bigger than that.
        internal static IEnumerable<EventData[]> Chunk(EventData[] items, int batchSize, int maxMessageBytes)
        {
            return CombinedMessage.Chunk(items, batchSize, maxMessageBytes, item => item.Body.Length).Select(chunk => chunk.ToArray());
        }

        // Combines the raw JSON bodies of multiple already-serialized EventData items into a single
        // message body, wrapped as { "count": N, "messages": [ ... ] }, without re-parsing each body.
        internal static EventData CombineEventData(EventData[] items)
        {
            return new EventData(CombinedMessage.Combine(items.Select(item => item.Body).ToList()));
        }

        // The export target's authentication details, overlaid with the stream's own connector properties
        // (CombineMessages, BatchSize, ...).
        internal static AzureEventHubConnectorJobData BuildConfiguration(IConnectorConnectionV2 authenticationDetails, IEnumerable<KeyValuePair<string, object>> connectorProperties)
        {
            var configuration = authenticationDetails.Authentication.ToDictionary(x => x.Key, x => x.Value);

            if (connectorProperties != null)
            {
                foreach (var property in connectorProperties)
                {
                    configuration[property.Key] = property.Value;
                }
            }

            return new AzureEventHubConnectorJobData(configuration);
        }

        public override async Task CreateContainer(ExecutionContext executionContext, Guid connectorProviderDefinitionId, IReadOnlyCreateContainerModelV2 model)
        {
            await Task.FromResult(0);
        }

        public override async Task EmptyContainer(ExecutionContext executionContext, IReadOnlyStreamModel streamModel)
        {
            await Task.FromResult(0);
        }

        public override async Task ArchiveContainer(ExecutionContext executionContext, IReadOnlyStreamModel streamModel)
        {
            // Event Hub has no container to archive; this only concerns streams that combine messages. Records left
            // over from before a stream stopped combining are sent by the background drain all the same.
            if (!CombinesMessages(streamModel))
            {
                return;
            }

            var outbox = GetOutbox(executionContext);
            if (outbox == null)
            {
                return;
            }

            // Records already accepted from the stream queue are sent - each to the export target it was queued
            // for - before their tables go. ArchiveAsync doesn't throw: archiving must never stop the stream from
            // being set up, and whatever can't be sent now stays for the background drain.
            await outbox.ArchiveAsync(executionContext.Organization.Id, streamModel.Id);
        }

        private static bool CombinesMessages(IReadOnlyStreamModel streamModel)
        {
            var properties = streamModel.ConnectorProperties?.ToDictionary(property => property.Key, property => property.Value);

            return properties != null && new AzureEventHubConnectorJobData(properties).CombineMessages;
        }

        public override async Task RenameContainer(ExecutionContext executionContext, IReadOnlyStreamModel streamModel, string oldContainerName)
        {
            await Task.FromResult(0);
        }

        public override async Task RemoveContainer(ExecutionContext executionContext, IReadOnlyStreamModel streamModel)
        {
            var outbox = GetOutbox(executionContext);
            if (outbox == null)
            {
                return;
            }

            try
            {
                await outbox.DropAsync(executionContext.Organization.Id, streamModel.Id);
            }
            catch (Exception ex)
            {
                // RemoveStreamEvent drops them too, and a table left behind is dropped by the drain once it finds
                // the stream gone.
                _logger.LogWarning(ex, "[AzureEventHub] Failed to drop the outbox tables of stream {StreamId}.", streamModel.Id);
            }
        }

        public override Task<string> GetValidMappingDestinationPropertyName(ExecutionContext executionContext, Guid providerDefinitionId, string name)
        {
            // Strip non-alpha numeric characters
            var result = Regex.Replace(name, @"[^A-Za-z0-9]+", "");

            return Task.FromResult(result);
        }

        public override async Task<string> GetValidContainerName(ExecutionContext executionContext, Guid providerDefinitionId, string name)
        {
            // Strip non-alpha numeric characters
            Uri uri;
            if (Uri.TryCreate(name, UriKind.Absolute, out uri))
            {
                return await Task.FromResult(uri.AbsolutePath);
            }
            else
            {
                return await Task.FromResult(name);
            }
        }

        public override async Task<IEnumerable<IConnectorContainer>> GetContainers(ExecutionContext executionContext, Guid providerDefinitionId)
        {
            return await Task.FromResult(new List<IConnectorContainer>());
        }

        public override async Task<ConnectionVerificationResult> VerifyConnection(ExecutionContext executionContext, IReadOnlyDictionary<string, object> config)
        {
            try
            {
                var configuration = new AzureEventHubConnectorJobData(config.ToDictionary(x => x.Key, x => x.Value));

                await using (var client = new EventHubProducerClient(configuration.ConnectionString, configuration.Name))
                {
                    //this is to validate if it has a valid 'Event Hub Name'
                    await client.GetEventHubPropertiesAsync();
                    await client.CloseAsync();
                }

                return new ConnectionVerificationResult(true);
            }
            catch (Exception ex)
            {
                if (ex.Message.Contains("The connection string could not be parsed") || ex.Message.Contains("No such host is known") || ex.Message.Contains("InvalidSignature") || ex.Message.Contains("The connection string used for an Event Hub client must specify") || ex.Message.Contains("Index was outside the bounds of the array"))
                {
                    return new ConnectionVerificationResult(false, $"Invalid connection string: {ex.Message}");
                }

                return ex.Message.Contains("The path to an Event Hub may be specified as part of the connection string or as a separate value, but not both") ? new ConnectionVerificationResult(false, $"Invalid event hub name: {ex.Message}") : new ConnectionVerificationResult(false, ex.Message);
            }
        }

        public override Task VerifyExistingContainer(ExecutionContext executionContext, IReadOnlyStreamModel streamModel)
        {
            return Task.FromResult(0);
        }

        public override async Task<SaveResult> StoreData(ExecutionContext executionContext, IReadOnlyStreamModel streamModel, IReadOnlyConnectorEntityData connectorEntityData)
        {
            var providerDefinitionId = streamModel.ConnectorProviderDefinitionId!.Value;

            var eventData = CreateEventData(streamModel, connectorEntityData);

            var config = await GetAuthenticationDetails(executionContext, providerDefinitionId);
            var configuration = BuildConfiguration(config, streamModel.ConnectorProperties);

            try
            {
                var outbox = configuration.CombineMessages ? GetOutbox(executionContext) : null;
                if (outbox != null)
                {
                    var key = new OutboxStreamKey(executionContext.Organization.Id, streamModel.Id, providerDefinitionId);

                    // While what is already queued can't be sent, don't accept more: ReQueue, as a failed send did
                    // before records went through the outbox, so the stream reports it and the backlog stays bounded.
                    if (outbox.IsBackedUp(key, configuration))
                    {
                        throw new InvalidOperationException(
                            $"Records of stream {streamModel.Id} for export target {providerDefinitionId} have been waiting to be sent for over {configuration.FlushIntervalSeconds}s + {EventHubOutboxDrainer.BackedUpAfter}. Check that the Azure Event Hub can be reached; new records are requeued until the backlog is sent.");
                    }

                    // Combined: append to the stream's outbox and return straight away. EventHubOutboxDrainer packs
                    // and sends it, so this handler doesn't wait for a flush.
                    await outbox.EnqueueAsync(key, configuration, eventData.Body.ToArray());
                }
                else
                {
                    await _buffer.Add(new StreamBufferPartition(streamModel.Id, configuration), eventData);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning("[AzureEventHub] {message}", ex.Message);

                return SaveResult.ReQueue;
            }

            return new SaveResult(SaveResultState.Success);
        }

        // Serializes one record into the Event Hub message body. In event mode (the only mode this connector
        // supports, see GetSupportedModes) the record is wrapped with TimeStamp/Epoch/VersionChangeType and the
        // stream's TargetName, so consumers reading several streams from one Event Hub can tell them apart.
        internal EventData CreateEventData(IReadOnlyStreamModel streamModel, IReadOnlyConnectorEntityData connectorEntityData)
        {
            // matching output format of previous version of the connector
            var data = connectorEntityData.Properties.ToDictionary(x => x.Name, x => x.Value);
            data.Add("Id", connectorEntityData.EntityId);

            if (connectorEntityData.PersistInfo != null)
            {
                data.Add("PersistHash", connectorEntityData.PersistInfo.PersistHash);
            }

            if (connectorEntityData.OriginEntityCode != null)
            {
                data.Add("OriginEntityCode", connectorEntityData.OriginEntityCode.ToString());
            }

            if (connectorEntityData.EntityType != null)
            {
                data.Add("EntityType", connectorEntityData.EntityType.ToString());
            }
            data.Add("Codes", connectorEntityData.EntityCodes.Select(c => c.ToString()));
            // end match previous version of the connector

            if (connectorEntityData.OutgoingEdges.SafeEnumerate().Any())
            {
                data.Add("OutgoingEdges", connectorEntityData.OutgoingEdges);
            }

            if (connectorEntityData.IncomingEdges.SafeEnumerate().Any())
            {
                data.Add("IncomingEdges", connectorEntityData.IncomingEdges);
            }

            if (connectorEntityData.StreamMode == StreamMode.EventStream)
            {
                var dataWrapper = new Dictionary<string, object>
                {
                    { "TimeStamp", _clockService.Now },
                    { "Epoch", _clockService.Now.ToUnixTimeSeconds() },
                    { "VersionChangeType", connectorEntityData.ChangeType.ToString() },
                    { "TargetName", streamModel.ContainerName },
                    { "Data", data }
                };

                data = dataWrapper;
            }
            else
            {
                data.Add("ChangeType", connectorEntityData.ChangeType.ToString());
            }

            return new EventData(Encoding.UTF8.GetBytes(JsonUtility.Serialize(data,
                new JsonSerializer
                {
                    Formatting = Formatting.Indented,
                    TypeNameHandling = TypeNameHandling.None, // don't want to expose our internal class names
                }))
            );
        }

        public override Task<ConnectorLatestEntityPersistInfo> GetLatestEntityPersistInfo(ExecutionContext executionContext, IReadOnlyStreamModel streamModel, Guid entityId)
        {
            throw new NotImplementedException();
        }

        public override Task<IAsyncEnumerable<ConnectorLatestEntityPersistInfo>> GetLatestEntityPersistInfos(ExecutionContext executionContext, IReadOnlyStreamModel streamModel)
        {
            throw new NotImplementedException();
        }

        public override IReadOnlyCollection<StreamMode> GetSupportedModes()
        {
            return new[]
            {
                StreamMode.EventStream,
            };
        }

        public virtual async Task<IConnectorConnectionV2> GetAuthenticationDetails(ExecutionContext executionContext, Guid providerDefinitionId)
        {
            return await AuthenticationDetailsHelper.GetAuthenticationDetails(executionContext, providerDefinitionId);
        }
    }
}
