using System;

namespace CluedIn.Connector.AzureEventHub.Outbox
{
    // Identifies one stream's outbox table in the StreamCache database. The organization id is part of the table
    // name so a pod that restarts can find every table with waiting rows, and the stream it belongs to, without
    // any other bookkeeping.
    internal sealed record OutboxStreamKey(Guid OrganizationId, Guid StreamId)
    {
        internal const string TablePrefix = "EventHubOutbox_";

        public string TableName => $"{TablePrefix}{OrganizationId:N}_{StreamId:N}";

        public string LockResource => $"{TablePrefix}{StreamId:N}";

        public static bool TryParseTableName(string tableName, out OutboxStreamKey key)
        {
            key = null;

            if (tableName == null || !tableName.StartsWith(TablePrefix, StringComparison.Ordinal))
            {
                return false;
            }

            var parts = tableName.Substring(TablePrefix.Length).Split('_');
            if (parts.Length != 2
                || !Guid.TryParseExact(parts[0], "N", out var organizationId)
                || !Guid.TryParseExact(parts[1], "N", out var streamId))
            {
                return false;
            }

            key = new OutboxStreamKey(organizationId, streamId);
            return true;
        }
    }
}
