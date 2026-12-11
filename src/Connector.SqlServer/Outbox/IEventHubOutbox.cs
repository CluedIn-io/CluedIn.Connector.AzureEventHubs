using System.Threading.Tasks;

namespace CluedIn.Connector.AzureEventHub.Outbox
{
    // What AzureEventHubConnector uses for streams that combine messages. Registered by
    // AzureEventHubConnectorComponent only when a StreamCache connection string is configured.
    internal interface IEventHubOutbox
    {
        // Adds a serialized record to the stream's outbox. The background drain sends it later.
        Task EnqueueAsync(OutboxStreamKey key, AzureEventHubConnectorJobData configuration, byte[] body);

        // Sends whatever is waiting (ignoring the batch size and flush interval), then drops the table.
        Task DrainAndDropAsync(OutboxStreamKey key, AzureEventHubConnectorJobData configuration);

        Task DropAsync(OutboxStreamKey key);
    }
}
