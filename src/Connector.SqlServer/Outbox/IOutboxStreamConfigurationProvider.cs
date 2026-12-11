using System.Threading.Tasks;

namespace CluedIn.Connector.AzureEventHub.Outbox
{
    internal interface IOutboxStreamConfigurationProvider
    {
        // The configuration to send the key's records with: the authentication of the key's export target merged
        // with the stream's connector properties. Null if the stream no longer exists, or the export target no
        // longer exists or isn't an Azure Event Hub - the records then have nowhere left to go.
        Task<AzureEventHubConnectorJobData> GetConfigurationAsync(OutboxStreamKey key);
    }
}
