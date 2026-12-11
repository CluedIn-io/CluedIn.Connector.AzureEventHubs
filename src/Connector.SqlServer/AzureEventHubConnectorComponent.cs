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
        private static readonly TimeSpan DatabaseCheckRetryDelay = TimeSpan.FromMinutes(1);

        private CancellationTokenSource _stopping = new();
        private IDisposable _removeStreamSubscription;

        // Created once; a restarted component starts the same one again (it is registered in the container once).
        private EventHubOutboxDrainer _outbox;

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

            _stopping = new CancellationTokenSource();
            StartOutbox(_stopping.Token);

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

        // Combined streams queue their records in outbox tables in the StreamCache database, see
        // EventHubOutboxDrainer. Until the outbox is registered - without a usable StreamCache database, or while
        // it is being checked - they use the in-memory buffer, which caps a combined message at
        // AzureEventHubConstants.DefaultFlushSize records.
        private void StartOutbox(CancellationToken stopping)
        {
            try
            {
                var connectionStrings = ApplicationContext.System.ConnectionStrings;
                var connectionString = connectionStrings.ConnectionStringExists(AzureEventHubConstants.StreamCacheConnectionStringKey)
                    ? connectionStrings.GetConnectionString(AzureEventHubConstants.StreamCacheConnectionStringKey)
                    : null;
                if (string.IsNullOrWhiteSpace(connectionString))
                {
                    Log.LogWarning("[AzureEventHub] No '{ConnectionStringKey}' connection string is configured. Streams that combine messages will use the in-memory buffer, with at most {FlushSize} records per message.",
                        AzureEventHubConstants.StreamCacheConnectionStringKey, AzureEventHubConstants.DefaultFlushSize);
                    return;
                }

                var store = new SqlEventHubOutboxStore(connectionString);

                // In the background: Start() mustn't wait for (or fail on) the database.
                _ = Task.Run(() => StartOutboxWhenTheDatabaseIsUsableAsync(store, stopping));
            }
            catch (Exception ex)
            {
                // E.g. a connection string that can't be parsed. Must not stop the connector from starting, and with
                // it every Event Hub stream.
                Log.LogError(ex, "[AzureEventHub] Could not set up the outbox in the '{ConnectionStringKey}' database. Streams that combine messages will use the in-memory buffer, with at most {FlushSize} records per message.",
                    AzureEventHubConstants.StreamCacheConnectionStringKey, AzureEventHubConstants.DefaultFlushSize);
            }
        }

        private async Task StartOutboxWhenTheDatabaseIsUsableAsync(SqlEventHubOutboxStore store, CancellationToken stopping)
        {
            // Every record a combined stream writes needs the database, and the first one for a table needs to be
            // able to create it: check both before switching combined streams over from the in-memory buffer.
            var usable = await RetryUntilSuccessfulAsync(
                store.CheckAsync,
                DatabaseCheckRetryDelay,
                (ex, attempt) =>
                {
                    if (attempt == 1)
                    {
                        Log.LogError(ex, "[AzureEventHub] The '{ConnectionStringKey}' database can't be reached, or its login can't create tables. Streams that combine messages use the in-memory buffer, with at most {FlushSize} records per message, until it can; checking again every {RetryDelay}.",
                            AzureEventHubConstants.StreamCacheConnectionStringKey, AzureEventHubConstants.DefaultFlushSize, DatabaseCheckRetryDelay);
                    }
                },
                stopping);
            if (!usable)
            {
                return;
            }

            IDisposable subscription = null;
            try
            {
                var outbox = _outbox ??= new EventHubOutboxDrainer(
                    Container.Resolve<ILogger<EventHubOutboxDrainer>>(),
                    store,
                    new OutboxStreamConfigurationProvider(ApplicationContext),
                    EventHubClientPool.Shared);

                subscription = ApplicationContext.System.Events.SubscribeAsync<RemoveStreamEvent>(async removeStreamEvent =>
                {
                    try
                    {
                        if (TryGetStreamKey(removeStreamEvent.EventData, out var organizationId, out var streamId))
                        {
                            await outbox.DropAsync(organizationId, streamId);
                        }
                    }
                    catch (Exception ex)
                    {
                        Log.LogWarning(ex, "[AzureEventHub] Failed to drop the outbox tables of a removed stream.");
                    }
                });

                // Same switch the Data Lake connectors use for their background export jobs.
                if (ConfigurationManagerEx.AppSettings.GetFlag("Streams.Processing.Enabled", true))
                {
                    _ = Task.Run(() => outbox.RunAsync(TimeSpan.FromMilliseconds(AzureEventHubConstants.OutboxPollIntervalMilliseconds), stopping));
                }

                // Registered last: StoreData only queues records in the outbox once it is registered, so if anything
                // above fails, combined streams keep using the in-memory buffer instead.
                if (!Container.Kernel.HasComponent(typeof(IEventHubOutbox)))
                {
                    Container.Register(Component.For<IEventHubOutbox>().Instance(outbox));
                }

                _removeStreamSubscription = subscription;
                Log.LogInformation("[AzureEventHub] Outbox started.");
            }
            catch (Exception ex)
            {
                subscription?.Dispose();

                Log.LogError(ex, "[AzureEventHub] Could not start the outbox in the '{ConnectionStringKey}' database. Streams that combine messages will use the in-memory buffer, with at most {FlushSize} records per message.",
                    AzureEventHubConstants.StreamCacheConnectionStringKey, AzureEventHubConstants.DefaultFlushSize);
            }
        }

        // Calls check until it succeeds (true) or stopping is cancelled (false), waiting retryDelay after each
        // failure.
        internal static async Task<bool> RetryUntilSuccessfulAsync(Func<Task> check, TimeSpan retryDelay, Action<Exception, int> onFailure, CancellationToken stopping)
        {
            for (var attempt = 1; !stopping.IsCancellationRequested; attempt++)
            {
                try
                {
                    await check();
                    return true;
                }
                catch (Exception ex)
                {
                    onFailure(ex, attempt);
                }

                try
                {
                    await Task.Delay(retryDelay, stopping);
                }
                catch (OperationCanceledException)
                {
                    return false;
                }
            }

            return false;
        }

        // RemoveStreamEvent's data is JSON with the organization ("AccountId") and stream ("StreamId") ids.
        internal static bool TryGetStreamKey(string eventData, out Guid organizationId, out Guid streamId)
        {
            organizationId = Guid.Empty;
            streamId = Guid.Empty;

            if (!(eventData?.TrimStart().StartsWith("{") ?? false))
            {
                return false;
            }

            try
            {
                var json = JObject.Parse(eventData);
                return Guid.TryParse(json.Value<string>("AccountId"), out organizationId)
                    && Guid.TryParse(json.Value<string>("StreamId"), out streamId);
            }
            catch (Exception ex) when (ex is Newtonsoft.Json.JsonException || ex is InvalidCastException || ex is FormatException)
            {
                return false;
            }
        }

        /// <summary>Stops this instance.</summary>
        public override void Stop()
        {
            if (State == ServiceState.Stopped)
                return;

            _stopping.Cancel();
            _removeStreamSubscription?.Dispose();
            _removeStreamSubscription = null;

            // Producer connections would otherwise stay open until the process exits. A later Start() (or send)
            // opens new ones.
            try
            {
                Task.Run(() => EventHubClientPool.Shared.CloseAllAsync()).Wait(TimeSpan.FromSeconds(10));
            }
            catch (Exception ex)
            {
                Log.LogWarning(ex, "[AzureEventHub] Failed to close the Event Hub connections.");
            }

            State = ServiceState.Stopped;
        }
    }
}
