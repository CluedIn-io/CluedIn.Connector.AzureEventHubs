using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace CluedIn.Connector.AzureEventHub.Outbox
{
    // Storage for the per-stream outbox tables. Rows are append-only: one row per change, deleted once sent.
    internal interface IEventHubOutboxStore
    {
        // Appends a record. Creates the stream's table first if it doesn't exist yet.
        Task EnqueueAsync(OutboxStreamKey key, byte[] body);

        Task<IReadOnlyList<OutboxStreamKey>> ListStreamsAsync();

        // Number and total body size of the first maxCount waiting rows, and the age of the oldest one. Reads no bodies.
        Task<OutboxPeek> PeekAsync(OutboxStreamKey key, int maxCount);

        // The oldest waiting rows, in insert order.
        Task<IReadOnlyList<OutboxRow>> ReadAsync(OutboxStreamKey key, int maxCount);

        Task DeleteAsync(OutboxStreamKey key, IReadOnlyCollection<long> ids);

        Task DropAsync(OutboxStreamKey key);

        // Takes the stream's drain lock, shared by every pod. Returns null if another pod holds it and it wasn't
        // released within timeoutMilliseconds. Dispose the result to release the lock.
        Task<IAsyncDisposable> TryAcquireDrainLockAsync(OutboxStreamKey key, int timeoutMilliseconds);
    }
}
