using System;
using System.Collections.Generic;
using CluedIn.Core.Crawling;

namespace CluedIn.Connector.AzureEventHub
{
    public class AzureEventHubConnectorJobData : CrawlJobData
    {
        public AzureEventHubConnectorJobData(IDictionary<string, object> configuration)
        {
            if (configuration == null)
            {
                return;
            }

            ConnectionString = GetValue<string>(configuration, AzureEventHubConstants.KeyName.ConnectionString);
            Name = GetValue<string>(configuration, AzureEventHubConstants.KeyName.Name);
            CombineMessages = GetBool(configuration, AzureEventHubConstants.KeyName.CombineMessages, false);

            // Out-of-range values (e.g. saved before the UI validation existed) are clamped rather than rejected.
            BatchSize = Math.Clamp(
                GetPositiveInt(configuration, AzureEventHubConstants.KeyName.BatchSize, AzureEventHubConstants.DefaultBatchSize),
                AzureEventHubConstants.MinBatchSize,
                AzureEventHubConstants.MaxBatchSize);
            MaxMessageSizeKb = Math.Clamp(
                GetPositiveInt(configuration, AzureEventHubConstants.KeyName.MaxMessageSizeKb, AzureEventHubConstants.DefaultMaxMessageSizeKb),
                AzureEventHubConstants.MinMaxMessageSizeKb,
                AzureEventHubConstants.MaxMaxMessageSizeKb);
            FlushIntervalSeconds = Math.Clamp(
                GetPositiveInt(configuration, AzureEventHubConstants.KeyName.FlushIntervalSeconds, AzureEventHubConstants.DefaultFlushIntervalSeconds),
                AzureEventHubConstants.MinFlushIntervalSeconds,
                AzureEventHubConstants.MaxFlushIntervalSeconds);
        }

        public string ConnectionString { get; set; }

        public string Name { get; set; }

        public bool CombineMessages { get; set; }

        public int BatchSize { get; set; }

        public int MaxMessageSizeKb { get; set; } = AzureEventHubConstants.DefaultMaxMessageSizeKb;

        public int FlushIntervalSeconds { get; set; } = AzureEventHubConstants.DefaultFlushIntervalSeconds;

        public int MaxMessageBytes => MaxMessageSizeKb * 1000;

        // Deliberately not the base class's GetValue<T>: that helper throws on a value it can't convert (e.g. an
        // empty or non-numeric string), whereas these settings need to fall back to defaultValue on anything they
        // can't parse - the exact format the UI posts these fields in wasn't confirmed when they were added.
        private static bool TryGetRawConfigValue(IDictionary<string, object> configuration, string key, out object raw)
        {
            return configuration.TryGetValue(key, out raw) && raw != null;
        }

        private static bool GetBool(IDictionary<string, object> configuration, string key, bool defaultValue)
        {
            if (!TryGetRawConfigValue(configuration, key, out var raw))
            {
                return defaultValue;
            }

            if (raw is bool b)
            {
                return b;
            }

            return bool.TryParse(raw.ToString(), out var parsed) ? parsed : defaultValue;
        }

        private static int GetPositiveInt(IDictionary<string, object> configuration, string key, int defaultValue)
        {
            if (!TryGetRawConfigValue(configuration, key, out var raw))
            {
                return defaultValue;
            }

            if (raw is int i && i > 0)
            {
                return i;
            }

            return int.TryParse(raw.ToString(), out var parsed) && parsed > 0 ? parsed : defaultValue;
        }

        protected bool Equals(AzureEventHubConnectorJobData other)
        {
            return ConnectionString == other.ConnectionString
                && Name == other.Name
                && CombineMessages == other.CombineMessages
                && BatchSize == other.BatchSize
                && MaxMessageSizeKb == other.MaxMessageSizeKb
                && FlushIntervalSeconds == other.FlushIntervalSeconds;
        }

        public override bool Equals(object obj)
        {
            if (ReferenceEquals(null, obj))
            {
                return false;
            }

            if (ReferenceEquals(this, obj))
            {
                return true;
            }

            if (obj.GetType() != this.GetType())
            {
                return false;
            }

            return Equals((AzureEventHubConnectorJobData)obj);
        }

        public override int GetHashCode()
        {
            return HashCode.Combine(ConnectionString, Name, CombineMessages, BatchSize, MaxMessageSizeKb, FlushIntervalSeconds);
        }

        public IDictionary<string, object> ToDictionary()
        {
            return new Dictionary<string, object> {
                { AzureEventHubConstants.KeyName.ConnectionString, ConnectionString },
                { AzureEventHubConstants.KeyName.Name, Name },
                { AzureEventHubConstants.KeyName.CombineMessages, CombineMessages },
                { AzureEventHubConstants.KeyName.BatchSize, BatchSize },
                { AzureEventHubConstants.KeyName.MaxMessageSizeKb, MaxMessageSizeKb },
                { AzureEventHubConstants.KeyName.FlushIntervalSeconds, FlushIntervalSeconds }
            };
        }
    }
}
