using System.Threading.Tasks;

namespace CluedIn.Connector.AzureEventHub.Outbox
{
    internal interface IOutboxStreamConfigurationProvider
    {
        // The configuration to send the key's records with: the authentication of the key's export target merged
        // with the stream's connector properties - or why there is none.
        Task<OutboxConfigurationLookup> GetConfigurationAsync(OutboxStreamKey key);
    }

    internal enum OutboxTargetStatus
    {
        Available,

        // The stream itself is confirmed deleted: its records can be dropped.
        StreamDeleted,

        // The export target the records were queued for wasn't found, or isn't an Azure Event Hub. Not on its own
        // proof that it is gone for good.
        TargetUnavailable,
    }

    internal sealed record OutboxConfigurationLookup(OutboxTargetStatus Status, AzureEventHubConnectorJobData Configuration = null)
    {
        public static OutboxConfigurationLookup Found(AzureEventHubConnectorJobData configuration) => new(OutboxTargetStatus.Available, configuration);

        public static readonly OutboxConfigurationLookup StreamDeleted = new(OutboxTargetStatus.StreamDeleted);

        public static readonly OutboxConfigurationLookup TargetUnavailable = new(OutboxTargetStatus.TargetUnavailable);
    }
}
