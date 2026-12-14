using System;
using System.Threading.Tasks;

namespace CluedIn.Connector.AzureEventHub.Outbox
{
    // What AzureEventHubConnector uses for streams that combine messages. Registered by
    // AzureEventHubConnectorComponent only when a StreamCache connection string is configured.
    internal interface IEventHubOutbox
    {
        // Adds a serialized record to the outbox of the stream and export target in the key. The background drain
        // sends it later.
        Task EnqueueAsync(OutboxStreamKey key, AzureEventHubConnectorJobData configuration, byte[] body);

        // Whether the key's table has records that have been waiting much longer than they should (its Event Hub
        // can't be reached, its key was rotated, ...). StoreData then ReQueues new records rather than accepting
        // them, so the stream reports the problem and the backlog doesn't keep growing.
        bool IsBackedUp(OutboxStreamKey key, AzureEventHubConnectorJobData configuration);

        // Sends what the stream had waiting when it was called, for every export target it has queued records for,
        // ignoring the batch size and flush interval, and drops each table that ends up empty. A table whose
        // records can't be sent right now, or that gets more records meanwhile, is kept for the background drain.
        // Gives up after EventHubOutboxDrainer.ArchiveTimeLimit. Doesn't throw.
        Task ArchiveAsync(Guid organizationId, Guid streamId);

        // Drops every outbox table of the stream without sending what is in them (the stream was deleted).
        Task DropAsync(Guid organizationId, Guid streamId);
    }
}
