using System.Linq;
using System.Threading.Tasks;
using CluedIn.Connector.AzureEventHub.Connector;
using CluedIn.Core;
using CluedIn.Core.Connectors;
using CluedIn.Core.Streams;

namespace CluedIn.Connector.AzureEventHub.Outbox
{
    // Looks a stream's configuration up from the platform, for a stream the drain found in the StreamCache database
    // but whose records weren't written by this pod since it started (e.g. after a restart).
    internal sealed class OutboxStreamConfigurationProvider : IOutboxStreamConfigurationProvider
    {
        private readonly ApplicationContext _applicationContext;

        public OutboxStreamConfigurationProvider(ApplicationContext applicationContext)
        {
            _applicationContext = applicationContext;
        }

        public async Task<AzureEventHubConnectorJobData> GetConfigurationAsync(OutboxStreamKey key)
        {
            var executionContext = _applicationContext.CreateExecutionContext(key.OrganizationId);
            var streamRepository = _applicationContext.Container.Resolve<IStreamRepository>();

#if CLUEDIN_V47
            var stream = await streamRepository.GetStream(executionContext, key.StreamId);
#else
            var stream = await streamRepository.GetStream(key.StreamId);
#endif

            var providerDefinitionId = stream?.ConnectorProviderDefinitionId;
            if (providerDefinitionId == null)
            {
                return null;
            }

            var providerDefinition = executionContext.Organization.Providers.AllProviderDefinitions
                .FirstOrDefault(definition => definition.Id == providerDefinitionId.Value);
            if (providerDefinition == null || providerDefinition.ProviderId != AzureEventHubConstants.ProviderId)
            {
                return null;
            }

            var authenticationDetails = await AuthenticationDetailsHelper.GetAuthenticationDetails(executionContext, providerDefinitionId.Value);

            return AzureEventHubConnector.BuildConfiguration(authenticationDetails, stream.ConnectorProperties);
        }
    }
}
