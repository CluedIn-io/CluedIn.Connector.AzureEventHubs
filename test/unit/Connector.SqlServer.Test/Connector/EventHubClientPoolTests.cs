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

        [Fact]
        public async Task CloseAll_ClosesEveryClient_AndTheNextSendOpensANewOne()
        {
            await _pool.SendAsync(_configuration, Events());

            await _pool.CloseAllAsync();
            await _pool.SendAsync(_configuration, Events());

            _clients[0].Verify(c => c.CloseAsync(It.IsAny<CancellationToken>()), Times.Once);
            Assert.Equal(2, _clients.Count);
        }

        private static EventData[] Events() => new[] { new EventData(new byte[] { 1 }) };

        private static Exception Failure(string name) => name switch
        {
            "MessageSizeExceeded" => new EventHubsException(false, "esb-event", "too big", EventHubsException.FailureReason.MessageSizeExceeded),
            "ServiceBusy" => new EventHubsException(true, "esb-event", "throttled", EventHubsException.FailureReason.ServiceBusy),
            "ServiceTimeout" => new EventHubsException(true, "esb-event", "timeout", EventHubsException.FailureReason.ServiceTimeout),
            "QuotaExceeded" => new EventHubsException(false, "esb-event", "quota", EventHubsException.FailureReason.QuotaExceeded),
            "Cancelled" => new OperationCanceledException(),
            "Unauthorized" => new UnauthorizedAccessException("key rotated"),
            "ServiceCommunicationProblem" => new EventHubsException(true, "esb-event", "connection lost", EventHubsException.FailureReason.ServiceCommunicationProblem),
            "ClientClosed" => new EventHubsException(false, "esb-event", "closed", EventHubsException.FailureReason.ClientClosed),
            "Disposed" => new ObjectDisposedException("client"),
            _ => throw new ArgumentOutOfRangeException(nameof(name)),
        };

        [Theory]
        [InlineData("MessageSizeExceeded")]
        [InlineData("ServiceBusy")]
        [InlineData("ServiceTimeout")]
        [InlineData("QuotaExceeded")]
        [InlineData("Cancelled")]
        [InlineData("Unauthorized")]
        public async Task AFailureOfOneSend_LeavesTheSharedClientOpen(string failureName)
        {
            var failure = Failure(failureName);
            await _pool.SendAsync(_configuration, Events());
            _clients[0].Setup(c => c.SendAsync(It.IsAny<IEnumerable<EventData>>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(failure);

            await Assert.ThrowsAnyAsync<Exception>(() => _pool.SendAsync(_configuration, Events()));

            _clients[0].Verify(c => c.CloseAsync(It.IsAny<CancellationToken>()), Times.Never);
            _clients[0].Reset();
            await _pool.SendAsync(_configuration, Events());
            Assert.Single(_clients);
        }

        [Theory]
        [InlineData("ServiceCommunicationProblem")]
        [InlineData("ClientClosed")]
        [InlineData("Disposed")]
        public async Task AConnectionFailure_ClosesTheClient_AndTheNextSendUsesANewOne(string failureName)
        {
            var failure = Failure(failureName);
            await _pool.SendAsync(_configuration, Events());
            _clients[0].Setup(c => c.SendAsync(It.IsAny<IEnumerable<EventData>>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(failure);

            await Assert.ThrowsAnyAsync<Exception>(() => _pool.SendAsync(_configuration, Events()));
            await _pool.SendAsync(_configuration, Events());

            _clients[0].Verify(c => c.CloseAsync(It.IsAny<CancellationToken>()), Times.Once);
            Assert.Equal(2, _clients.Count);
        }
    }
}
