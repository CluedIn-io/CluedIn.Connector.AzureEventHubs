using System;

namespace CluedIn.Connector.AzureEventHub
{
    // Buffer partition key for AzureEventHubConnector. Several streams can share one export target, so their
    // configurations compare equal; the stream id keeps each stream's records in its own partition, so one
    // flush (and therefore one combined message) never mixes records from different streams. Configuration is
    // still part of the key, so changing a stream's CombineMessages/BatchSize starts a fresh partition with the
    // new settings.
    internal sealed record StreamBufferPartition(Guid StreamId, AzureEventHubConnectorJobData Configuration);
}
