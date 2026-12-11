using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Azure.Messaging.EventHubs;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;

namespace CluedIn.Connector.AzureEventHub.Outbox
{
    // Sends combined Event Hub messages from the outbox tables (one per stream and export target).
    //
    // StoreData only appends a record to its stream's outbox and returns, so the RabbitMQ handler no longer waits
    // for a flush and the batch size is no longer capped by the stream queue's prefetch count. Every pod polls the
    // outbox tables; a table is drained when it has a full message waiting (by count or by size) or its oldest
    // record is older than the stream's flush interval. Only one pod drains a table at a time (SQL app lock). Rows
    // go out in insert order, packed up to BatchSize records and MaxMessageSizeKb, each chunk as its own Event Hub
    // message, and are deleted once sent. A table that has stayed empty for a while is dropped, so idle and
    // no-longer-combined streams aren't polled forever; the next record re-creates it.
    //
    // Delivery is at least once: if a pod dies after a send but before deleting the rows it sent, the next drain
    // sends them again.
    internal sealed class EventHubOutboxDrainer : IEventHubOutbox
    {
        // A cached configuration - passed in by StoreData or looked up by the drain itself - is refreshed after
        // this long. StoreData refreshes it with every record this pod handles, but when a stream's records move
        // to another pod after its settings or credentials change, this pod must not keep using the old ones.
        private static readonly TimeSpan ConfigurationLifetime = TimeSpan.FromMinutes(1);
        private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromMinutes(1);
        private static readonly TimeSpan EmptyTableLifetime = TimeSpan.FromMinutes(10);
        private const int ArchiveLockTimeoutMilliseconds = 30_000;

        private readonly ILogger _logger;
        private readonly IEventHubOutboxStore _store;
        private readonly IOutboxStreamConfigurationProvider _configurationProvider;
        private readonly IEventHubSender _sender;
        private readonly Func<DateTimeOffset> _utcNow;

        private readonly ConcurrentDictionary<OutboxStreamKey, CachedConfiguration> _configurations = new();
        private readonly ConcurrentDictionary<OutboxStreamKey, Retry> _retries = new();
        private readonly ConcurrentDictionary<OutboxStreamKey, byte> _activeDrains = new();
        private readonly ConcurrentDictionary<OutboxStreamKey, DateTimeOffset> _emptySince = new();

        public EventHubOutboxDrainer(
            ILogger logger,
            IEventHubOutboxStore store,
            IOutboxStreamConfigurationProvider configurationProvider,
            IEventHubSender sender,
            Func<DateTimeOffset> utcNow = null)
        {
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _store = store ?? throw new ArgumentNullException(nameof(store));
            _configurationProvider = configurationProvider ?? throw new ArgumentNullException(nameof(configurationProvider));
            _sender = sender ?? throw new ArgumentNullException(nameof(sender));
            _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        }

        public async Task EnqueueAsync(OutboxStreamKey key, AzureEventHubConnectorJobData configuration, byte[] body)
        {
            _configurations[key] = new CachedConfiguration(configuration, _utcNow());

            await _store.EnqueueAsync(key, body);
        }

        public async Task ArchiveAsync(Guid organizationId, Guid streamId)
        {
            IReadOnlyList<OutboxStreamKey> keys;
            try
            {
                keys = await _store.ListAsync(organizationId, streamId);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[AzureEventHub] Could not look up the outbox tables of stream {StreamId}. Anything waiting in them is sent by the background drain.", streamId);
                return;
            }

            foreach (var key in keys)
            {
                try
                {
                    await using var drainLock = await _store.TryAcquireDrainLockAsync(key, ArchiveLockTimeoutMilliseconds);
                    if (drainLock == null)
                    {
                        _logger.LogWarning("[AzureEventHub] Timed out waiting for another pod to finish draining {TableName} of stream {StreamId}. Keeping it; the background drain sends what is left.", key.TableName, key.StreamId);
                        continue;
                    }

                    // Looked up afresh: the stream's settings have usually just changed. The key's export target is
                    // the one these records were queued for, even if the stream now exports somewhere else.
                    var configuration = await _configurationProvider.GetConfigurationAsync(key);
                    if (configuration == null)
                    {
                        await DropUnsendableAsync(key);
                        continue;
                    }

                    _configurations[key] = new CachedConfiguration(configuration, _utcNow());

                    await DrainLockedAsync(key, configuration, ignoreThresholds: true);

                    if (await _store.DropIfEmptyAsync(key))
                    {
                        Forget(key);
                        _logger.LogInformation("[AzureEventHub] Sent what was waiting in {TableName} of stream {StreamId} and dropped it.", key.TableName, key.StreamId);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "[AzureEventHub] Could not send what is waiting in {TableName} of stream {StreamId}. Keeping it; the background drain retries.", key.TableName, key.StreamId);
                }
            }
        }

        public async Task DropAsync(Guid organizationId, Guid streamId)
        {
            foreach (var key in await _store.ListAsync(organizationId, streamId))
            {
                Forget(key);

                if (await _store.DropAsync(key))
                {
                    _logger.LogInformation("[AzureEventHub] Dropped outbox table {TableName} of stream {StreamId}.", key.TableName, key.StreamId);
                }
            }
        }

        private void Forget(OutboxStreamKey key)
        {
            _configurations.TryRemove(key, out _);
            _retries.TryRemove(key, out _);
            _emptySince.TryRemove(key, out _);
        }

        // The stream, or the export target the records were queued for, is gone: nothing can be sent anywhere.
        private async Task DropUnsendableAsync(OutboxStreamKey key)
        {
            var peek = await _store.PeekAsync(key, AzureEventHubConstants.MaxBatchSize);
            Forget(key);

            if (await _store.DropAsync(key) && peek.Count > 0)
            {
                _logger.LogWarning(
                    "[AzureEventHub] Stream {StreamId} or its export target {ProviderDefinitionId} no longer exists, or is no longer an Azure Event Hub. Dropped its outbox table with {Count} unsent record(s).",
                    key.StreamId,
                    key.ProviderDefinitionId,
                    peek.Count >= AzureEventHubConstants.MaxBatchSize ? $"{peek.Count}+" : peek.Count.ToString());
            }
        }

        // Polls until cancelled.
        public async Task RunAsync(TimeSpan pollInterval, CancellationToken cancellationToken)
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    await PollOnceAsync();
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "[AzureEventHub] Failed to check the Event Hub outbox tables.");
                }

                try
                {
                    await Task.Delay(pollInterval, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }

        // Starts a drain for each stream that has an outbox table and isn't already being drained by this pod or
        // waiting to retry after a failure. Streams drain independently, so a slow or failing Event Hub doesn't
        // hold up other streams. Returns the drains it started (for tests).
        internal async Task<Task[]> PollOnceAsync()
        {
            var started = new List<Task>();

            foreach (var key in await _store.ListAsync())
            {
                if (_retries.TryGetValue(key, out var retry) && retry.NotBefore > _utcNow())
                {
                    continue;
                }

                if (!_activeDrains.TryAdd(key, 0))
                {
                    continue;
                }

                started.Add(Task.Run(async () =>
                {
                    try
                    {
                        await DrainIfDueAsync(key);
                    }
                    finally
                    {
                        _activeDrains.TryRemove(key, out _);
                    }
                }));
            }

            return started.ToArray();
        }

        internal async Task DrainIfDueAsync(OutboxStreamKey key)
        {
            try
            {
                var configuration = await GetConfigurationAsync(key);
                if (configuration == null)
                {
                    await DropUnsendableAsync(key);
                    return;
                }

                // Cheap check (no bodies, no lock) first: most polls of a quiet stream end here.
                var peek = await _store.PeekAsync(key, configuration.BatchSize);
                if (peek.Count == 0)
                {
                    _retries.TryRemove(key, out _);
                    await DropIfIdleAsync(key);
                    return;
                }

                _emptySince.TryRemove(key, out _);

                if (!IsDue(peek, configuration))
                {
                    // Whatever failed before has since been sent by another pod.
                    _retries.TryRemove(key, out _);
                    return;
                }

                await using (var drainLock = await _store.TryAcquireDrainLockAsync(key, 0))
                {
                    if (drainLock == null)
                    {
                        // Another pod is draining this table; a failure here before is its business now.
                        _retries.TryRemove(key, out _);
                        return;
                    }

                    await DrainLockedAsync(key, configuration, ignoreThresholds: false);
                }

                _retries.TryRemove(key, out _);
            }
            catch (Exception ex)
            {
                var retry = _retries.AddOrUpdate(
                    key,
                    _ => new Retry(1, _utcNow() + GetRetryDelay(1)),
                    (_, previous) => new Retry(previous.Failures + 1, _utcNow() + GetRetryDelay(previous.Failures + 1)));

                _logger.LogWarning(ex, "[AzureEventHub] Failed to send waiting records for stream {StreamId} (attempt {Attempt}). The records stay in the outbox and are retried after {RetryAt}.",
                    key.StreamId, retry.Failures, retry.NotBefore);
            }
        }

        // Drops a table once this pod has seen it empty for EmptyTableLifetime.
        private async Task DropIfIdleAsync(OutboxStreamKey key)
        {
            var now = _utcNow();
            if (now - _emptySince.GetOrAdd(key, now) < EmptyTableLifetime)
            {
                return;
            }

            await using var drainLock = await _store.TryAcquireDrainLockAsync(key, 0);
            if (drainLock == null)
            {
                return;
            }

            if (await _store.DropIfEmptyAsync(key))
            {
                Forget(key);
                _logger.LogDebug("[AzureEventHub] Dropped idle outbox table {TableName} of stream {StreamId}.", key.TableName, key.StreamId);
            }
            else
            {
                _emptySince.TryRemove(key, out _);
            }
        }

        private static TimeSpan GetRetryDelay(int failures)
        {
            var seconds = Math.Pow(2, Math.Min(failures - 1, 10));
            return TimeSpan.FromSeconds(Math.Min(seconds, MaxRetryDelay.TotalSeconds));
        }

        // Due when a full message is waiting - by count, or by size - or the oldest record has waited the interval.
        private static bool IsDue(OutboxPeek peek, AzureEventHubConnectorJobData configuration)
        {
            return peek.Count > 0
                && (peek.Count >= configuration.BatchSize
                    || CombinedMessage.WrapperOverheadBytes + peek.TotalBytes + peek.Count > configuration.MaxMessageBytes
                    || peek.OldestAgeMilliseconds >= configuration.FlushIntervalSeconds * 1000L);
        }

        // Must hold the stream's drain lock. Sends full messages for as long as there are full batches waiting;
        // a partial batch is only sent once its oldest record has waited for the flush interval (or straight away
        // when ignoreThresholds is set).
        internal async Task DrainLockedAsync(OutboxStreamKey key, AzureEventHubConnectorJobData configuration, bool ignoreThresholds)
        {
            var flushIntervalMilliseconds = configuration.FlushIntervalSeconds * 1000L;

            while (true)
            {
                var rows = await _store.ReadAsync(key, configuration.BatchSize, configuration.MaxMessageBytes);
                if (rows.Count == 0)
                {
                    return;
                }

                // Rows are in insert order, so the first one is the oldest.
                var flushPartial = ignoreThresholds || rows[0].AgeMilliseconds >= flushIntervalMilliseconds;

                var chunks = CombinedMessage.Chunk(rows, configuration.BatchSize, configuration.MaxMessageBytes, row => row.Body.Length).ToList();
                var sentAny = false;

                for (var i = 0; i < chunks.Count; i++)
                {
                    // Every chunk but the last was closed because it was full (by count or by size). The last one
                    // may just be all that is waiting so far; hold it back for more records unless it is due, or it
                    // is a single record already over the max message size on its own.
                    var isFull = i < chunks.Count - 1
                        || chunks[i].Count >= configuration.BatchSize
                        || CombinedMessage.WrapperOverheadBytes + chunks[i].Sum(row => row.Body.Length + 1L) > configuration.MaxMessageBytes;
                    if (!isFull && !flushPartial)
                    {
                        break;
                    }

                    await SendAndDeleteAsync(key, configuration, chunks[i]);
                    sentAny = true;
                }

                // The read stops at BatchSize rows or at the first row that doesn't fit in a message. If it stopped
                // at neither, it got everything that was waiting.
                var readEverything = rows.Count < configuration.BatchSize
                    && CombinedMessage.WrapperOverheadBytes + rows.Sum(row => row.Body.Length + 1L) < configuration.MaxMessageBytes;

                if (!sentAny || readEverything)
                {
                    // Nothing more is due, or everything that was waiting when we read has gone. Records added
                    // since are picked up by the next poll.
                    return;
                }
            }
        }

        private async Task SendAndDeleteAsync(OutboxStreamKey key, AzureEventHubConnectorJobData configuration, IReadOnlyList<OutboxRow> chunk)
        {
            try
            {
                var body = CombinedMessage.Combine(chunk.Select(row => new ReadOnlyMemory<byte>(row.Body)).ToList());
                await _sender.SendAsync(configuration, new[] { new EventData(body) });
            }
            catch (EventHubsException ex) when (ex.Reason == EventHubsException.FailureReason.MessageSizeExceeded)
            {
                if (chunk.Count == 1)
                {
                    // A single record too big for the Event Hub on its own can never be sent. Keeping it would block
                    // every record behind it in the stream forever.
                    _logger.LogError(ex, "[AzureEventHub] A record of stream {StreamId} (entity {EntityId}, {Bytes} bytes) is larger than the Event Hub accepts and was discarded. Lower the size of what the stream exports for it and re-process the entity to send it again.",
                        key.StreamId, GetEntityId(chunk[0].Body), chunk[0].Body.Length);
                    await _store.DeleteAsync(key, new[] { chunk[0].Id });
                    return;
                }

                // The Event Hub's limit is below the configured max message size (e.g. a Basic tier namespace):
                // send the two halves separately instead, still in order.
                _logger.LogWarning("[AzureEventHub] A combined message of {Count} records for stream {StreamId} was larger than the Event Hub accepts. Sending it in smaller parts - consider lowering the stream's max message size.",
                    chunk.Count, key.StreamId);
                var half = chunk.Count / 2;
                await SendAndDeleteAsync(key, configuration, chunk.Take(half).ToList());
                await SendAndDeleteAsync(key, configuration, chunk.Skip(half).ToList());
                return;
            }

            await _store.DeleteAsync(key, chunk.Select(row => row.Id).ToList());
        }

        // The entity id of a serialized record ({"Data": {"Id": ...}} in event mode), for the log.
        private static string GetEntityId(byte[] body)
        {
            try
            {
                var json = JObject.Parse(Encoding.UTF8.GetString(body));
                return (string)(json["Data"]?["Id"] ?? json["Id"]) ?? "unknown";
            }
            catch
            {
                return "unknown";
            }
        }

        private async Task<AzureEventHubConnectorJobData> GetConfigurationAsync(OutboxStreamKey key)
        {
            var lookupStartedAt = _utcNow();
            if (_configurations.TryGetValue(key, out var cached) && lookupStartedAt - cached.CachedAt < ConfigurationLifetime)
            {
                return cached.Configuration;
            }

            var configuration = await _configurationProvider.GetConfigurationAsync(key);
            if (configuration != null)
            {
                // Don't overwrite a configuration StoreData passed in while we were looking this one up.
                var lookedUp = new CachedConfiguration(configuration, lookupStartedAt);
                _configurations.AddOrUpdate(key, lookedUp, (_, existing) => existing.CachedAt > lookupStartedAt ? existing : lookedUp);
            }

            return configuration;
        }

        private sealed record CachedConfiguration(AzureEventHubConnectorJobData Configuration, DateTimeOffset CachedAt);

        private sealed record Retry(int Failures, DateTimeOffset NotBefore);
    }
}
