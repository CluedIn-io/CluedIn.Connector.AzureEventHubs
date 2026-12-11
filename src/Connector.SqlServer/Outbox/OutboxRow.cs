namespace CluedIn.Connector.AzureEventHub.Outbox
{
    // One waiting record. AgeMilliseconds is measured by SQL Server (now - EnqueuedAt) so that every pod agrees on
    // when a stream's flush interval has passed, whatever its own clock says.
    internal sealed record OutboxRow(long Id, byte[] Body, long AgeMilliseconds);

    internal readonly record struct OutboxPeek(int Count, long? OldestAgeMilliseconds);
}
