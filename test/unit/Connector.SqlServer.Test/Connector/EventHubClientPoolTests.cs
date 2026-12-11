using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Azure.Messaging.EventHubs;
using Azure.Messaging.EventHubs.Producer;
using Moq;
using Xunit;

namespace CluedIn.Connector.AzureEventHub.Unit.Tests.Connector
{
    public class EventHubClientPoolTests
    {
        private readonly List<Mock<EventHubProducerClient>> _clients = new();
        private readonly EventHubClientPool _pool;
        private readonly AzureEventHubConnectorJobData _configuration = new(new Dictionary<string, object>
        {
            { AzureEventHubConstants.KeyName.ConnectionString, "Endpoint=sb://example.servicebus.windows.net/" },
            { AzureEventHubConstants.KeyName.Name, "esb-event" },
        });

        public EventHubClientPoolTests()
        {
            _pool = new EventHubClientPool((_, _) =>
            {
                var client = new Mock<EventHubProducerClient>();
                _clients.Add(client);
                return client.Object;
            });
        }

        private static EventData[] Events() => new[] { new EventData(new byte[] { 1 }) };

        [Theory]
        [InlineData(EventHubsException.FailureReason.MessageSizeExceeded)]
        [InlineData(EventHubsException.FailureReason.ServiceBusy)]
        public async Task AMessageTheEventHubRejects_LeavesTheSharedClientOpen(EventHubsException.FailureReason reason)
        {
            await _pool.SendAsync(_configuration, Events());
            _clients[0].Setup(c => c.SendAsync(It.IsAny<IEnumerable<EventData>>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new EventHubsException(false, "esb-event", "rejected", reason));

            await Assert.ThrowsAsync<EventHubsException>(() => _pool.SendAsync(_configuration, Events()));

            _clients[0].Verify(c => c.CloseAsync(It.IsAny<CancellationToken>()), Times.Never);
            _clients[0].Reset();
            await _pool.SendAsync(_configuration, Events());
            Assert.Single(_clients);
        }

        [Fact]
        public async Task AConnectionFailure_ClosesTheClient_AndTheNextSendUsesANewOne()
        {
            await _pool.SendAsync(_configuration, Events());
            _clients[0].Setup(c => c.SendAsync(It.IsAny<IEnumerable<EventData>>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new EventHubsException(true, "esb-event", "connection lost", EventHubsException.FailureReason.ServiceCommunicationProblem));

            await Assert.ThrowsAsync<EventHubsException>(() => _pool.SendAsync(_configuration, Events()));
            await _pool.SendAsync(_configuration, Events());

            _clients[0].Verify(c => c.CloseAsync(It.IsAny<CancellationToken>()), Times.Once);
            Assert.Equal(2, _clients.Count);
        }
    }
}
