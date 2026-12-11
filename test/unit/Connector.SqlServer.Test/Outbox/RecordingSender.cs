using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Azure.Messaging.EventHubs;
using CluedIn.Connector.AzureEventHub.Outbox;
using Newtonsoft.Json.Linq;
using Xunit;

namespace CluedIn.Connector.AzureEventHub.Unit.Tests.Outbox
{
    internal sealed class RecordingSender : IEventHubSender
    {
        public ConcurrentQueue<(AzureEventHubConnectorJobData Configuration, JObject Message, int Bytes)> Sent { get; } = new();

        // Called before each send; throw from it to simulate a failure.
        public Func<EventData, Task> OnSend { get; set; } = _ => Task.CompletedTask;

        public async Task SendAsync(AzureEventHubConnectorJobData configuration, IEnumerable<EventData> events)
        {
            var batch = events.ToList();
            Assert.Single(batch);

            await OnSend(batch[0]);

            var body = batch[0].Body.ToArray();
            Sent.Enqueue((configuration, JObject.Parse(Encoding.UTF8.GetString(body)), body.Length));
        }

        public List<int> MessageCounts => Sent.Select(s => (int)s.Message["count"]).ToList();

        public List<string> AllRecordIds => Sent.SelectMany(s => s.Message["messages"]!.Select(m => (string)m["id"])).ToList();
    }
}
