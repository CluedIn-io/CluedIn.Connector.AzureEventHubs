using System.Collections.Generic;
using System.Threading.Tasks;
using Azure.Messaging.EventHubs;

namespace CluedIn.Connector.AzureEventHub.Outbox
{
    internal interface IEventHubSender
    {
        // Sends the events as one Event Hub batch.
        Task SendAsync(AzureEventHubConnectorJobData configuration, IEnumerable<EventData> events);
    }
}
