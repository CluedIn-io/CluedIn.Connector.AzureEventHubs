using System.Threading.Tasks;

namespace CluedIn.Connector.AzureEventHub.Outbox
{
    internal interface IOutboxStreamConfigurationProvider
    {
        // The stream's current export target configuration (authentication merged with the stream's own
        // connector properties), or null if the stream no longer exists or no longer exports to Event Hub.
        Task<AzureEventHubConnectorJobData> GetConfigurationAsync(OutboxStreamKey key);
    }
}
