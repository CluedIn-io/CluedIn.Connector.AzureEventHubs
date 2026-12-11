using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CluedIn.Connector.AzureEventHub.Outbox;

namespace CluedIn.Connector.AzureEventHub.Unit.Tests.Outbox
{
    // Behaves like SqlEventHubOutboxStore (identity ids, insert order, table created on first write, lock per
    // stream), with ages measured against a test clock instead of SQL Server's.
    internal sealed class InMemoryOutboxStore : IEventHubOutboxStore
    {
        private readonly Func<DateTimeOffset> _utcNow;
        private readonly Dictionary<OutboxStreamKey, List<(long Id, byte[] Body, DateTimeOffset EnqueuedAt)>> _tables = new();
        private readonly Dictionary<OutboxStreamKey, SemaphoreSlim> _locks = new();
        private long _nextId;

        public InMemoryOutboxStore(Func<DateTimeOffset> utcNow)
        {
            _utcNow = utcNow;
        }

        public int ReadCount { get; private set; }

        public bool TableExists(OutboxStreamKey key)
        {
            lock (_tables)
            {
                return _tables.ContainsKey(key);
            }
        }

        public int RowCount(OutboxStreamKey key)
        {
            lock (_tables)
            {
                return _tables.TryGetValue(key, out var rows) ? rows.Count : 0;
            }
        }

        public Task EnqueueAsync(OutboxStreamKey key, byte[] body)
        {
            lock (_tables)
            {
                if (!_tables.TryGetValue(key, out var rows))
                {
                    _tables[key] = rows = new();
                }

                rows.Add((++_nextId, body, _utcNow()));
            }

            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<OutboxStreamKey>> ListStreamsAsync()
        {
            lock (_tables)
            {
                return Task.FromResult<IReadOnlyList<OutboxStreamKey>>(_tables.Keys.ToList());
            }
        }

        public Task<OutboxPeek> PeekAsync(OutboxStreamKey key, int maxCount)
        {
            lock (_tables)
            {
                if (!_tables.TryGetValue(key, out var rows) || rows.Count == 0)
                {
                    return Task.FromResult(new OutboxPeek(0, 0, null));
                }

                var first = rows.OrderBy(r => r.Id).Take(maxCount).ToList();
                return Task.FromResult(new OutboxPeek(first.Count, first.Sum(r => (long)r.Body.Length), Age(rows[0].EnqueuedAt)));
            }
        }

        public Task<IReadOnlyList<OutboxRow>> ReadAsync(OutboxStreamKey key, int maxCount)
        {
            lock (_tables)
            {
                ReadCount++;

                if (!_tables.TryGetValue(key, out var rows))
                {
                    return Task.FromResult<IReadOnlyList<OutboxRow>>(Array.Empty<OutboxRow>());
                }

                return Task.FromResult<IReadOnlyList<OutboxRow>>(rows
                    .OrderBy(r => r.Id)
                    .Take(maxCount)
                    .Select(r => new OutboxRow(r.Id, r.Body, Age(r.EnqueuedAt)))
                    .ToList());
            }
        }

        public Task DeleteAsync(OutboxStreamKey key, IReadOnlyCollection<long> ids)
        {
            lock (_tables)
            {
                if (_tables.TryGetValue(key, out var rows))
                {
                    rows.RemoveAll(r => ids.Contains(r.Id));
                }
            }

            return Task.CompletedTask;
        }

        public Task DropAsync(OutboxStreamKey key)
        {
            lock (_tables)
            {
                _tables.Remove(key);
            }

            return Task.CompletedTask;
        }

        public async Task<IAsyncDisposable> TryAcquireDrainLockAsync(OutboxStreamKey key, int timeoutMilliseconds)
        {
            SemaphoreSlim semaphore;
            lock (_locks)
            {
                if (!_locks.TryGetValue(key, out semaphore))
                {
                    _locks[key] = semaphore = new SemaphoreSlim(1, 1);
                }
            }

            return await semaphore.WaitAsync(timeoutMilliseconds) ? new Releaser(semaphore) : null;
        }

        private long Age(DateTimeOffset enqueuedAt) => (long)(_utcNow() - enqueuedAt).TotalMilliseconds;

        private sealed class Releaser : IAsyncDisposable
        {
            private readonly SemaphoreSlim _semaphore;

            public Releaser(SemaphoreSlim semaphore) => _semaphore = semaphore;

            public ValueTask DisposeAsync()
            {
                _semaphore.Release();
                return default;
            }
        }
    }
}
