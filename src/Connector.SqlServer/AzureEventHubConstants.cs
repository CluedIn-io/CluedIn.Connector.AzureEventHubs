using System;
using System.Collections.Generic;
using CluedIn.Core.Net.Mail;
using CluedIn.Core.Providers;

namespace CluedIn.Connector.AzureEventHub
{
    public class AzureEventHubConstants
    {
        public struct KeyName
        {
            public const string ConnectionString = "connectinString";
            public const string Name = "name";
            public const string CombineMessages = "combineMessages";
            public const string BatchSize = "batchSize";
            public const string MaxMessageSizeKb = "maxMessageSizeKb";
            public const string FlushIntervalSeconds = "flushIntervalSeconds";
        }

        public const int DefaultBatchSize = 20;
        public const int MinBatchSize = 1;
        // Combined messages are packed from the StreamCache outbox (see EventHubOutboxDrainer), not from the
        // in-memory buffer, so BatchSize is no longer tied to the RabbitMQ prefetch count.
        public const int MaxBatchSize = 1000;

        // Max size of one combined message body, in KB (1 KB = 1000 bytes). The Standard/Premium tiers cap a
        // message at 1 MB (1,048,576 bytes); 1000 KB leaves room for AMQP framing on top of the body.
        public const int DefaultMaxMessageSizeKb = 800;
        public const int MinMaxMessageSizeKb = 1;
        public const int MaxMaxMessageSizeKb = 1000;
        public const int DefaultMaxMessageBytes = DefaultMaxMessageSizeKb * 1000;

        // How long a stream's oldest waiting record may sit in the outbox before a partial batch is sent anyway.
        public const int DefaultFlushIntervalSeconds = 30;
        public const int MinFlushIntervalSeconds = 1;
        public const int MaxFlushIntervalSeconds = 3600;

        // How often each pod checks the outbox tables for work.
        public const int OutboxPollIntervalMilliseconds = 1000;

        // In-memory buffer, used for streams that don't combine messages (and for combined streams when no
        // StreamCache connection string is configured). Its flush size is tied to the platform's default
        // RabbitMQ prefetch count, see the comment in AzureEventHubConnector's constructor.
        public const int DefaultFlushSize = 50;
        public const int FlushTimeoutMilliseconds = 10000;

        // Same connection string key the Data Lake connectors use for their stream cache tables.
        public const string StreamCacheConnectionStringKey = "StreamCache";

        public const string ConnectorName = "AzureEventConnector";
        public const string ConnectorComponentName = "AzureEventConnector";
        public const string ConnectorDescription = "Supports publishing of data to Azure Event Hubs.";
        public const string Uri = "https://docs.microsoft.com/en-us/azure/event-hubs/event-hubs-about";

        public static readonly Guid ProviderId = Guid.Parse("{F6178E19-6168-449C-B4B6-F9810E86C1C2}");
        public const string ProviderName = "Azure Event Hub Connector";
        public const bool SupportsConfiguration = false;
        public const bool SupportsWebHooks = false;
        public const bool SupportsAutomaticWebhookCreation = false;
        public const bool RequiresAppInstall = false;
        public const string AppInstallUrl = null;
        public const string ReAuthEndpoint = null;

        public static IList<string> ServiceType = new List<string> { "Connector" };
        public static IList<string> Aliases = new List<string> { "AzureEventConnector" };
        public const string IconResourceName = "Resources.Event-Hubs.svg";
        public const string Instructions = "Provide authentication instructions here, if applicable";
        public const IntegrationType Type = IntegrationType.Connector;
        public const string Category = "Connectivity";
        public const string Details = "Supports publishing of data to Azure Event Hubs.";

        public static AuthMethods AuthMethods = new AuthMethods
        {
            Token = new Control[]
            {
                new Control
                {
                    Name = KeyName.ConnectionString,
                    DisplayName = "Connection String",
                    Type = "input",
                    IsRequired = true,
                    ValidationRules = new List<Dictionary<string, string>>()
                    {
                        new() {
                            { "regex", "\\s" },
                            { "message", "Spaces are not allowed" }
                        }
                    },
                },
                new Control
                {
                    Name = KeyName.Name,
                    DisplayName = "Event Hub Name",
                    Type = "input",
                    IsRequired = true,
                    ValidationRules = new List<Dictionary<string, string>>()
                    {
                        new() {
                            { "regex", "\\s" },
                            { "message", "Spaces are not allowed" }
                        }
                    },
                }
            }
        };

        // The UI shows the validation message when the regex MATCHES, so each of these matches anything that is
        // NOT a whole number in the setting's range (covered by AzureEventHubConstantsTests). All three settings are
        // optional, so an empty value (meaning the default) doesn't match either.
        internal const string BatchSizeValidationRegex = "^(?!(|[1-9][0-9]{0,2}|1000)$).*$";
        internal const string MaxMessageSizeKbValidationRegex = "^(?!(|[1-9][0-9]{0,2}|1000)$).*$";
        internal const string FlushIntervalSecondsValidationRegex = "^(?!(|[1-9][0-9]{0,2}|[1-2][0-9]{3}|3[0-5][0-9]{2}|3600)$).*$";

        public static IEnumerable<Control> Properties = new List<Control>
        {
            new Control
            {
                Name = KeyName.CombineMessages,
                DisplayName = "Combine multiple records into a single Event Hub message",
                Help = "When enabled, records are combined into a single message wrapped as {\"count\": N, \"messages\": [...]} instead of being sent individually - make sure your downstream consumer can parse this format. Records wait in the StreamCache database until a message is full or the flush interval has passed.",
                Type = "checkbox",
                IsRequired = false,
            },
            new Control
            {
                Name = KeyName.BatchSize,
                DisplayName = "Batch size",
                Help = $"Maximum records per combined message, {MinBatchSize}-{MaxBatchSize} (default {DefaultBatchSize}). Only applies when combining messages is enabled.",
                Type = "input",
                IsRequired = false,
                ValidationRules = new List<Dictionary<string, string>>()
                {
                    new() {
                        { "regex", BatchSizeValidationRegex },
                        { "message", $"Must be a whole number from {MinBatchSize} to {MaxBatchSize}" }
                    }
                },
            },
            new Control
            {
                Name = KeyName.MaxMessageSizeKb,
                DisplayName = "Max message size (KB)",
                Help = $"Maximum size of a combined message in KB, {MinMaxMessageSizeKb}-{MaxMaxMessageSizeKb} (default {DefaultMaxMessageSizeKb}). A message is sent early when the next record would take it over this size. Must be below your Event Hub tier's limit (1 MB on Standard, 256 KB on Basic). Only applies when combining messages is enabled.",
                Type = "input",
                IsRequired = false,
                ValidationRules = new List<Dictionary<string, string>>()
                {
                    new() {
                        { "regex", MaxMessageSizeKbValidationRegex },
                        { "message", $"Must be a whole number from {MinMaxMessageSizeKb} to {MaxMaxMessageSizeKb}" }
                    }
                },
            },
            new Control
            {
                Name = KeyName.FlushIntervalSeconds,
                DisplayName = "Flush interval (seconds)",
                Help = $"Longest time a record waits for its message to fill up, {MinFlushIntervalSeconds}-{MaxFlushIntervalSeconds} seconds (default {DefaultFlushIntervalSeconds}). When it passes, the waiting records are sent even if there are fewer than the batch size. Only applies when combining messages is enabled.",
                Type = "input",
                IsRequired = false,
                ValidationRules = new List<Dictionary<string, string>>()
                {
                    new() {
                        { "regex", FlushIntervalSecondsValidationRegex },
                        { "message", $"Must be a whole number from {MinFlushIntervalSeconds} to {MaxFlushIntervalSeconds}" }
                    }
                },
            },
        };

        public static readonly ComponentEmailDetails ComponentEmailDetails = new ComponentEmailDetails {
            Features = new Dictionary<string, string>
            {
                                       { "Connectivity",        "Expenses and Invoices against customers" }
                                   },
            Icon = ProviderIconFactory.CreateConnectorUri(ProviderId),
            ProviderName = ProviderName,
            ProviderId = ProviderId,
            Webhooks = SupportsWebHooks
        };

        public static IProviderMetadata CreateProviderMetadata()
        {
            return new ProviderMetadata {
                Id = ProviderId,
                ComponentName = ConnectorName,
                Name = ProviderName,
                Type = "Connector",
                SupportsConfiguration = SupportsConfiguration,
                SupportsWebHooks = SupportsWebHooks,
                SupportsAutomaticWebhookCreation = SupportsAutomaticWebhookCreation,
                RequiresAppInstall = RequiresAppInstall,
                AppInstallUrl = AppInstallUrl,
                ReAuthEndpoint = ReAuthEndpoint,
                ComponentEmailDetails = ComponentEmailDetails
            };
        }
    }
}
