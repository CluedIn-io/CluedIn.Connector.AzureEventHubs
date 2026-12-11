using System;
using System.Linq;
using System.Threading.Tasks;
using CluedIn.Connector.AzureEventHub.Connector;
using CluedIn.Core;
using CluedIn.Core.Connectors;
using CluedIn.Core.Data.Relational;
using CluedIn.Core.Streams;
using CluedIn.Core.Streams.Models;

namespace CluedIn.Connector.AzureEventHub.Outbox
{
    // Looks a table's configuration up from the platform, for a table the drain found in the StreamCache database
    // whose records weren't written by this pod in the last minute (e.g. after a restart, or when the stream's
    // records are handled by another pod).
    internal sealed class OutboxStreamConfigurationProvider : IOutboxStreamConfigurationProvider
    {
        private readonly ApplicationContext _applicationContext;

        public OutboxStreamConfigurationProvider(ApplicationContext applicationContext)
        {
            _applicationContext = applicationContext;
        }

        public async Task<OutboxConfigurationLookup> GetConfigurationAsync(OutboxStreamKey key)
        {
            using var executionContext = _applicationContext.CreateExecutionContext(key.OrganizationId);

            var stream = await FindStreamAsync(() =>
            {
                var streamRepository = _applicationContext.Container.Resolve<IStreamRepository>();
#if CLUEDIN_V47
                return streamRepository.GetStream(executionContext, key.StreamId);
#else
                return streamRepository.GetStream(key.StreamId);
#endif
            });
            if (stream == null)
            {
                return OutboxConfigurationLookup.StreamDeleted;
            }

            // The export target the records were queued for, which isn't necessarily the stream's current one.
            // Read straight from its datastore: Providers.AllProviderDefinitions (and GetProviderDefinition) also
            // leave out definitions whose provider isn't resolvable or enabled yet, e.g. early in a pod's start-up.
            var providerDefinition = executionContext.Organization.DataStores.GetDataStore<ProviderDefinition>().GetById(executionContext, key.ProviderDefinitionId);
            if (providerDefinition == null || providerDefinition.ProviderId != AzureEventHubConstants.ProviderId)
            {
                return OutboxConfigurationLookup.TargetUnavailable;
            }

            var authenticationDetails = await AuthenticationDetailsHelper.GetAuthenticationDetails(executionContext, key.ProviderDefinitionId);

            return OutboxConfigurationLookup.Found(AzureEventHubConnector.BuildConfiguration(authenticationDetails, stream.ConnectorProperties));
        }

        // IStreamRepository.GetStream throws NotFoundException for a stream that doesn't exist (and older versions
        // return null).
        internal static async Task<StreamModel> FindStreamAsync(Func<Task<StreamModel>> getStream)
        {
            try
            {
                return await getStream();
            }
            catch (NotFoundException)
            {
                return null;
            }
        }
    }
}
