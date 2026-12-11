using System.Collections.Generic;
using System.Threading.Tasks;
using Azure.Messaging.EventHubs;
using Azure.Messaging.EventHubs.Producer;
using CluedIn.Connector.AzureEventHub.Outbox;

namespace CluedIn.Connector.AzureEventHub
{
    // One EventHubProducerClient per physical Event Hub, shared by every stream that sends to it.
    internal sealed class EventHubClientPool : IEventHubSender
    {
        // Keyed by (ConnectionString, Name) rather than the full AzureEventHubConnectorJobData: those two fields
        // are all that determine which physical Event Hub connection/producer client is needed, so streams that
        // share an export target also share its client. Keying on the full JobData would mean routinely tuning
        // BatchSize/CombineMessages, or adding streams, leaks a producer client - and its underlying AMQP
        // connection - since nothing here ever evicts or disposes a superseded entry.
        private readonly Dictionary<(string ConnectionString, string Name), EventHubProducerClient> _cache = new();

        // Sends for different streams can run concurrently. Guards only the dictionary access itself, never an
        // await, so concurrent sends to different clients are unaffected.
        private readonly object _cacheLock = new();

        public async Task SendAsync(AzureEventHubConnectorJobData configuration, IEnumerable<EventData> events)
        {
            var clientKey = (configuration.ConnectionString, configuration.Name);

            EventHubProducerClient client;
            lock (_cacheLock)
            {
                if (!_cache.TryGetValue(clientKey, out client))
                {
                    _cache.Add(clientKey, client = new EventHubProducerClient(configuration.ConnectionString, configuration.Name));
                }
            }

            try
            {
                await client.SendAsync(events);
            }
            catch
            {
                lock (_cacheLock)
                {
                    // Only evict the entry if it is still the client that failed - a concurrent send may already
                    // have replaced it.
                    if (_cache.TryGetValue(clientKey, out var cached) && ReferenceEquals(cached, client))
                    {
                        _cache.Remove(clientKey);
                    }
                }

                // The client that just failed is evicted so a fresh one is created next time - but leaving it
                // open here would leak its underlying AMQP connection, since nothing else ever closes it. Best
                // effort: a failure to close must not shadow the original send failure being rethrown below.
                try
                {
                    await client.CloseAsync();
                }
                catch
                {
                    // ignored - the send failure below is the one that matters
                }

                throw;
            }
        }
    }
}
