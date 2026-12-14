using System;

namespace CluedIn.Connector.AzureEventHub.Outbox
{
    // Identifies one outbox table in the StreamCache database: the records one stream queued for one export target.
    //
    // The export target is part of the key so that records always go to the Event Hub they were queued for: when a
    // stream is pointed at another export target, what is still waiting for the old one drains to the old one from
    // its own table, while new records queue up in a new table. The organization id is part of the table name so a
    // pod that restarts can find every table with waiting rows, and what it belongs to, without other bookkeeping.
    internal sealed record OutboxStreamKey(Guid OrganizationId, Guid StreamId, Guid ProviderDefinitionId)
    {
        internal const string TablePrefix = "EventHubOutbox_";

        // 15 + 3 * 32 + 2 = 113 characters, within SQL Server's 128.
        public string TableName => $"{TablePrefix}{OrganizationId:N}_{StreamId:N}_{ProviderDefinitionId:N}";

        public string LockResource => $"{TablePrefix}{StreamId:N}_{ProviderDefinitionId:N}";

        // LIKE pattern matching every outbox table (any organization, stream and export target).
        public static string AllTablesPattern => $"{TablePrefix.Replace("_", "[_]")}%";

        // LIKE pattern matching every outbox table of the stream, whichever export target.
        public static string StreamTablePattern(Guid organizationId, Guid streamId) =>
            $"{TablePrefix.Replace("_", "[_]")}{organizationId:N}[_]{streamId:N}[_]%";

        public static bool TryParseTableName(string tableName, out OutboxStreamKey key)
        {
            key = null;

            if (tableName == null || !tableName.StartsWith(TablePrefix, StringComparison.Ordinal))
            {
                return false;
            }

            var parts = tableName.Substring(TablePrefix.Length).Split('_');
            if (parts.Length != 3
                || !Guid.TryParseExact(parts[0], "N", out var organizationId)
                || !Guid.TryParseExact(parts[1], "N", out var streamId)
                || !Guid.TryParseExact(parts[2], "N", out var providerDefinitionId))
            {
                return false;
            }

            key = new OutboxStreamKey(organizationId, streamId, providerDefinitionId);
            return true;
        }
    }
}
