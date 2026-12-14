using System;
using System.Threading.Tasks;
using CluedIn.Connector.AzureEventHub.Outbox;
using CluedIn.Core;
using CluedIn.Core.Streams.Models;
using Xunit;

namespace CluedIn.Connector.AzureEventHub.Unit.Tests.Outbox
{
    public class OutboxStreamConfigurationProviderTests
    {
        [Fact]
        public async Task AStreamTheRepositoryCantFind_IsTreatedAsGone()
        {
            // StreamRepository.GetStream throws rather than returning null for a deleted stream.
            var stream = await OutboxStreamConfigurationProvider.FindStreamAsync(() => throw new NotFoundException("Cannot find stream by ID"));

            Assert.Null(stream);
        }

        [Fact]
        public async Task OtherLookupFailures_AreNotTreatedAsGone()
        {
            await Assert.ThrowsAsync<TimeoutException>(() => OutboxStreamConfigurationProvider.FindStreamAsync(() => throw new TimeoutException()));
        }

        [Fact]
        public async Task AFoundStream_IsReturned()
        {
            var model = new StreamModel { Id = Guid.NewGuid() };

            Assert.Same(model, await OutboxStreamConfigurationProvider.FindStreamAsync(() => Task.FromResult(model)));
        }
    }
}
