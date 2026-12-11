using System;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Castle.MicroKernel.Registration;
using CluedIn.Connector.AzureEventHub.Connector;
using CluedIn.Connector.AzureEventHub.Outbox;
using CluedIn.Core;
using CluedIn.Core.Accounts;
using CluedIn.Core.Configuration;
using CluedIn.Core.Data.Relational;
using CluedIn.Core.DataStore.Entities;
using CluedIn.Core.Events.Types;
using CluedIn.Core.Providers;
using CluedIn.Core.Server;
using CluedIn.Core.Streams;
using CluedIn.Core.Streams.Models;
using ComponentHost;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;

namespace CluedIn.Connector.AzureEventHub
{
    [Component(AzureEventHubConstants.ProviderName, "Providers", ComponentType.Service, ServerComponents.ProviderWebApi, Components.Server, Components.DataStores, Isolation = ComponentIsolation.NotIsolated)]
    public sealed class AzureEventHubConnectorComponent : ServiceApplicationComponent<IServer>
    {
        private readonly CancellationTokenSource _stopping = new();
        private IDisposable _removeStreamSubscription;

        /**********************************************************************************************************
         * CONSTRUCTOR
         **********************************************************************************************************/

        /// <summary>
        /// Initializes a new instance of the <see cref="AzureEventHubConnectorComponent" /> class.
        /// </summary>
        /// <param name="componentInfo">The component information.</param>
        public AzureEventHubConnectorComponent(ComponentInfo componentInfo) : base(componentInfo)
        {
            // Dev. Note: Potential for compiler warning here ... CA2214: Do not call overridable methods in constructors
            //   this class has been sealed to prevent the CA2214 waring being raised by the compiler
            Container.Register(Component.For<AzureEventHubConnectorComponent>().Instance(this));

            //Container.Register(Component.For<ISqlClient>().ImplementedBy<SqlClient>().OnlyNewServices());
        }

        /**********************************************************************************************************
         * METHODS
         **********************************************************************************************************/

        /// <summary>Starts this instance.</summary>
        public override void Start()
        {

            Container.Install(new InstallComponents());

            var asm = Assembly.GetExecutingAssembly();
            Container.Register(Types.FromAssembly(asm).BasedOn<IProvider>().WithServiceFromInterface().If(t => !t.IsAbstract).LifestyleSingleton());
            Container.Register(Types.FromAssembly(asm).BasedOn<IEntityActionBuilder>().WithServiceFromInterface().If(t => !t.IsAbstract).LifestyleSingleton());

            StartOutbox();

            #region Set existing streams to EventMode
            Task.Run(async () =>
            {
                var startedAt = DateTime.Now;

                IStreamRepository streamRepository = null;
                while (streamRepository == null)
                {
                    if (DateTime.Now.Subtract(startedAt).TotalMinutes > 10)
                    {
                        Log.LogWarning($"Timeout resolving {nameof(IStreamRepository)}");
                        return;
                    }

                    try
                    {
                        streamRepository = Container.Resolve<IStreamRepository>();
                    }
                    catch
                    {
                        await Task.Delay(1000);
                    }
                }

                var orgDataStore = ApplicationContext.System.Organization.DataStores.GetDataStore<OrganizationProfile>();
                var organizationProfiles = await orgDataStore.SelectAsync(ApplicationContext.System.CreateExecutionContext(), _ => true);

                foreach (var organizationProfile in organizationProfiles)
                {
                    var executionContext = ApplicationContext.CreateExecutionContext(organizationProfile.Id);
#if CLUEDIN_V47
                    var streams = await streamRepository.GetAllStreams(executionContext).ToList();
#else
                    var streams = streamRepository.GetAllStreams().ToList();
#endif

                    foreach (var provider in executionContext.Organization.Providers.AllProviderDefinitions.Where(x =>
                                 x.ProviderId == AzureEventHubConstants.ProviderId))
                    {
                        foreach (var stream in streams.Where(s => s.ConnectorProviderDefinitionId == provider.Id))
                        {
                            if (stream.Mode != StreamMode.EventStream)
                            {
                                var model = new SetupConnectorModel
                                {
                                    ConnectorProviderDefinitionId = provider.Id,
                                    Mode = StreamMode.EventStream,
                                    ContainerName = stream.ContainerName,
                                    DataTypes =
#if CLUEDIN_V47
                                        (await streamRepository.GetStreamMappings(executionContext, stream.Id))
#else
                                        (await streamRepository.GetStreamMappings(stream.Id))
#endif
                                        .Select(x => new DataTypeEntry
                                        {
                                            Key = x.SourceDataType,
                                            Type = x.SourceObjectType
                                        }).ToList(),
                                    ExistingContainerAction = ExistingContainerActionEnum.Archive,
                                    ExportIncomingEdges = stream.ExportIncomingEdges,
                                    ExportOutgoingEdges = stream.ExportOutgoingEdges,
                                    OldContainerName = stream.ContainerName,
                                };

                                Log.LogInformation($"Setting {nameof(StreamMode.EventStream)} for stream '{stream.Name}' ({stream.Id})");

#if CLUEDIN_V47
                                await streamRepository.SetupConnector(executionContext, stream.Id, model);
#else
                                await streamRepository.SetupConnector(stream.Id, model, executionContext);
#endif
                            }
                        }
                    }
                }
            });
            #endregion

            this.Log.LogInformation("[AzureEventHub] Azure Event Registered");
            State = ServiceState.Started;
        }

        // Combined streams queue their records in per-stream outbox tables in the StreamCache database, see
        // EventHubOutboxDrainer. Without a StreamCache connection string they fall back to the in-memory buffer,
        // which caps a combined message at AzureEventHubConstants.DefaultFlushSize records.
        private void StartOutbox()
        {
            var connectionStrings = ApplicationContext.System.ConnectionStrings;
            if (!connectionStrings.ConnectionStringExists(AzureEventHubConstants.StreamCacheConnectionStringKey))
            {
                Log.LogWarning("[AzureEventHub] No '{ConnectionStringKey}' connection string is configured. Streams that combine messages will use the in-memory buffer, with at most {FlushSize} records per message.",
                    AzureEventHubConstants.StreamCacheConnectionStringKey, AzureEventHubConstants.DefaultFlushSize);
                return;
            }

            var store = new SqlEventHubOutboxStore(connectionStrings.GetConnectionString(AzureEventHubConstants.StreamCacheConnectionStringKey));
            var drainer = new EventHubOutboxDrainer(
                Container.Resolve<ILogger<EventHubOutboxDrainer>>(),
                store,
                new OutboxStreamConfigurationProvider(ApplicationContext),
                new EventHubClientPool());

            Container.Register(Component.For<IEventHubOutbox>().Instance(drainer));

            _removeStreamSubscription = ApplicationContext.System.Events.SubscribeAsync<RemoveStreamEvent>(async removeStreamEvent =>
            {
                if (!TryGetStreamKey(removeStreamEvent.EventData, out var key))
                {
                    return;
                }

                try
                {
                    await drainer.DropAsync(key);
                }
                catch (Exception ex)
                {
                    Log.LogWarning(ex, "[AzureEventHub] Failed to drop the outbox table of removed stream {StreamId}.", key.StreamId);
                }
            });

            // Same switch the Data Lake connectors use for their background export jobs.
            if (ConfigurationManagerEx.AppSettings.GetFlag("Streams.Processing.Enabled", true))
            {
                _ = Task.Run(() => drainer.RunAsync(TimeSpan.FromMilliseconds(AzureEventHubConstants.OutboxPollIntervalMilliseconds), _stopping.Token));
                Log.LogInformation("[AzureEventHub] Outbox drain started.");
            }
        }

        // RemoveStreamEvent's data is JSON with the organization ("AccountId") and stream ("StreamId") ids.
        internal static bool TryGetStreamKey(string eventData, out OutboxStreamKey key)
        {
            key = null;

            if (!(eventData?.TrimStart().StartsWith("{") ?? false))
            {
                return false;
            }

            var json = JObject.Parse(eventData);
            if (!Guid.TryParse(json.Value<string>("AccountId"), out var organizationId)
                || !Guid.TryParse(json.Value<string>("StreamId"), out var streamId))
            {
                return false;
            }

            key = new OutboxStreamKey(organizationId, streamId);
            return true;
        }

        /// <summary>Stops this instance.</summary>
        public override void Stop()
        {
            if (State == ServiceState.Stopped)
                return;

            _stopping.Cancel();
            _removeStreamSubscription?.Dispose();

            State = ServiceState.Stopped;
        }
    }
}
