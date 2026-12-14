using System.Linq;
using System.Text.RegularExpressions;
using CluedIn.Connector.AzureEventHub;
using Xunit;

namespace CluedIn.Connector.AzureEventHub.Unit.Tests
{
    public class AzureEventHubConstantsTests
    {
        // The UI shows a property's validation message when its regex MATCHES, so each regex must:
        //   - NOT match any whole number inside the setting's range (valid input, no error)
        //   -     match everything else (out of range or not a whole number, show the error)
        public class ValidationRegexTests
        {
            public static TheoryData<string, int, int> Settings => new()
            {
                { AzureEventHubConstants.BatchSizeValidationRegex, AzureEventHubConstants.MinBatchSize, AzureEventHubConstants.MaxBatchSize },
                { AzureEventHubConstants.MaxMessageSizeKbValidationRegex, AzureEventHubConstants.MinMaxMessageSizeKb, AzureEventHubConstants.MaxMaxMessageSizeKb },
                { AzureEventHubConstants.FlushIntervalSecondsValidationRegex, AzureEventHubConstants.MinFlushIntervalSeconds, AzureEventHubConstants.MaxFlushIntervalSeconds },
            };

            private static bool IsInvalid(string pattern, string value) => Regex.IsMatch(value, pattern);

            [Theory]
            [MemberData(nameof(Settings))]
            public void EveryWholeNumberInRange_IsValid(string pattern, int min, int max)
            {
                for (var i = min; i <= max; i++)
                {
                    Assert.False(IsInvalid(pattern, i.ToString()), $"Pattern should not flag in-range value {i}");
                }
            }

            [Theory]
            [MemberData(nameof(Settings))]
            public void WholeNumbersOutsideTheRange_AreInvalid(string pattern, int min, int max)
            {
                foreach (var value in Enumerable.Range(0, min).Concat(Enumerable.Range(max + 1, 10_000)))
                {
                    Assert.True(IsInvalid(pattern, value.ToString()), $"Pattern should flag out-of-range value {value}");
                }
            }

            [Theory]
            [MemberData(nameof(Settings))]
            public void NonNumericOrPaddedInput_IsInvalid(string pattern, int min, int max)
            {
                foreach (var value in new[] { " ", "abc", "1.5", "2 0", "-1", "01", " 5", "5 ", "+5" })
                {
                    Assert.True(IsInvalid(pattern, value), $"Pattern should flag '{value}' (range {min}-{max})");
                }
            }

            [Theory]
            [MemberData(nameof(Settings))]
            public void AnEmptyValue_IsValid_BecauseItMeansTheDefault(string pattern, int min, int max)
            {
                Assert.False(IsInvalid(pattern, ""), $"Pattern should accept an empty value (range {min}-{max})");
            }

            [Fact]
            public void DefaultsAreInsideTheirRanges()
            {
                Assert.False(IsInvalid(AzureEventHubConstants.BatchSizeValidationRegex, AzureEventHubConstants.DefaultBatchSize.ToString()));
                Assert.False(IsInvalid(AzureEventHubConstants.MaxMessageSizeKbValidationRegex, AzureEventHubConstants.DefaultMaxMessageSizeKb.ToString()));
                Assert.False(IsInvalid(AzureEventHubConstants.FlushIntervalSecondsValidationRegex, AzureEventHubConstants.DefaultFlushIntervalSeconds.ToString()));
            }
        }
    }
}
