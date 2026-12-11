using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace CluedIn.Connector.AzureEventHub.Outbox
{
    // Storage for the outbox tables. Rows are append-only: one row per change, deleted once sent.
    internal interface IEventHubOutboxStore
    {
        // Appends a record. Creates the table first if it doesn't exist yet.
        Task EnqueueAsync(OutboxStreamKey key, byte[] body);

        // Every outbox table.
        Task<IReadOnlyList<OutboxStreamKey>> ListAsync();

        // The outbox tables of one stream (one per export target it has queued records for).
        Task<IReadOnlyList<OutboxStreamKey>> ListAsync(Guid organizationId, Guid streamId);

        // Number and total body size of the first maxCount waiting rows, and the age of the oldest one. Reads no bodies.
        Task<OutboxPeek> PeekAsync(OutboxStreamKey key, int maxCount);

        // The oldest waiting rows, in insert order: at most maxCount of them, and only as many as fit in a combined
        // message of maxMessageBytes, plus the first row that doesn't (so a read always returns at least one row
        // if there is any). Keeps a read to about one message's worth of bodies.
        Task<IReadOnlyList<OutboxRow>> ReadAsync(OutboxStreamKey key, int maxCount, int maxMessageBytes);

        // The id of the newest waiting row, or null if there are none.
        Task<long?> GetLastIdAsync(OutboxStreamKey key);

        Task DeleteAsync(OutboxStreamKey key, IReadOnlyCollection<long> ids);

        // Drops the table whatever it holds. Returns whether there was a table to drop.
        Task<bool> DropAsync(OutboxStreamKey key);

        // Drops the table only if it is empty, atomically: a record enqueued at the same time either lands first
        // (and the table stays) or lands after the drop (and re-creates the table). Returns whether it dropped it.
        Task<bool> DropIfEmptyAsync(OutboxStreamKey key);

        // Takes the table's drain lock, shared by every pod. Returns null if another pod holds it and it wasn't
        // released within timeoutMilliseconds (0: don't wait). Dispose the result to release the lock.
        Task<IAsyncDisposable> TryAcquireDrainLockAsync(OutboxStreamKey key, int timeoutMilliseconds);
    }
}
