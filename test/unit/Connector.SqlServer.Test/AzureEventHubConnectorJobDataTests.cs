using System.Collections.Generic;
using Xunit;

namespace CluedIn.Connector.AzureEventHub.Unit.Tests
{
    public class AzureEventHubConnectorJobDataTests
    {
        private static AzureEventHubConnectorJobData Create(params (string Key, object Value)[] values)
        {
            var configuration = new Dictionary<string, object>();
            foreach (var (key, value) in values)
            {
                configuration[key] = value;
            }

            return new AzureEventHubConnectorJobData(configuration);
        }

        [Fact]
        public void MissingSettings_UseTheDefaults()
        {
            var jobData = Create();

            Assert.False(jobData.CombineMessages);
            Assert.Equal(20, jobData.BatchSize);
            Assert.Equal(800, jobData.MaxMessageSizeKb);
            Assert.Equal(800_000, jobData.MaxMessageBytes);
            Assert.Equal(30, jobData.FlushIntervalSeconds);
        }

        [Theory]
        [InlineData(500, 500)]
        [InlineData("1000", 1000)]
        [InlineData(1001, 1000)]
        [InlineData("abc", 20)]
        [InlineData(0, 20)]
        public void BatchSize_AcceptsUpTo1000(object value, int expected)
        {
            Assert.Equal(expected, Create((AzureEventHubConstants.KeyName.BatchSize, value)).BatchSize);
        }

        [Theory]
        [InlineData(256, 256)]
        [InlineData("900", 900)]
        [InlineData(5000, 1000)]
        [InlineData("", 800)]
        public void MaxMessageSizeKb_IsParsedAndClamped(object value, int expected)
        {
            var jobData = Create((AzureEventHubConstants.KeyName.MaxMessageSizeKb, value));

            Assert.Equal(expected, jobData.MaxMessageSizeKb);
            Assert.Equal(expected * 1000, jobData.MaxMessageBytes);
        }

        [Theory]
        [InlineData(5, 5)]
        [InlineData("60", 60)]
        [InlineData(99999, 3600)]
        [InlineData(null, 30)]
        public void FlushIntervalSeconds_IsParsedAndClamped(object value, int expected)
        {
            Assert.Equal(expected, Create((AzureEventHubConstants.KeyName.FlushIntervalSeconds, value)).FlushIntervalSeconds);
        }

        [Fact]
        public void NewSettings_ArePartOfEquality()
        {
            // The in-memory buffer is partitioned by configuration, so a changed setting must start a new partition.
            var a = Create((AzureEventHubConstants.KeyName.MaxMessageSizeKb, 500));
            var b = Create((AzureEventHubConstants.KeyName.MaxMessageSizeKb, 600));
            var c = Create((AzureEventHubConstants.KeyName.FlushIntervalSeconds, 10));

            Assert.NotEqual(a, b);
            Assert.NotEqual(Create(), c);
            Assert.Equal(a, Create((AzureEventHubConstants.KeyName.MaxMessageSizeKb, "500")));
            Assert.Equal(a.GetHashCode(), Create((AzureEventHubConstants.KeyName.MaxMessageSizeKb, "500")).GetHashCode());
        }

        [Fact]
        public void ToDictionary_RoundTrips()
        {
            var jobData = Create(
                (AzureEventHubConstants.KeyName.CombineMessages, true),
                (AzureEventHubConstants.KeyName.BatchSize, 500),
                (AzureEventHubConstants.KeyName.MaxMessageSizeKb, 900),
                (AzureEventHubConstants.KeyName.FlushIntervalSeconds, 15));

            Assert.Equal(jobData, new AzureEventHubConnectorJobData(jobData.ToDictionary()));
        }
    }
}
