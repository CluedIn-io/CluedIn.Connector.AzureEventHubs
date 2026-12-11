using System;
using System.Linq;
using System.Text;
using Azure.Messaging.EventHubs;
using CluedIn.Connector.AzureEventHub;
using CluedIn.Connector.AzureEventHub.Connector;
using Newtonsoft.Json.Linq;
using Xunit;

namespace CluedIn.Connector.AzureEventHub.Unit.Tests.Connector
{
    // Covers AzureEventHubConnector.Chunk and .CombineEventData - the two helpers behind the opt-in
    // message-combining feature (AzureEventHubConstants.KeyName.CombineMessages / BatchSize / MaxMessageSizeKb). Both are
    // internal static and exposed to this assembly via [InternalsVisibleTo] in src/Connector.SqlServer/AssemblyInfo.cs.
    public class AzureEventHubConnectorMessageCombiningTests
    {
        private static EventData CreateEventData(string body) => new EventData(Encoding.UTF8.GetBytes(body));

        private static string GetBody(EventData eventData) => Encoding.UTF8.GetString(eventData.Body.ToArray());

        private const int MaxBytes = AzureEventHubConstants.DefaultMaxMessageBytes;

        public class ChunkTests
        {
            [Fact]
            public void EmptyInput_YieldsNoChunks()
            {
                var chunks = AzureEventHubConnector.Chunk(Array.Empty<EventData>(), 10, MaxBytes).ToArray();

                Assert.Empty(chunks);
            }

            [Fact]
            public void FewerItemsThanBatchSize_YieldsSingleChunkWithAllItems()
            {
                var items = new[] { CreateEventData("{}"), CreateEventData("{}") };

                var chunks = AzureEventHubConnector.Chunk(items, 10, MaxBytes).ToArray();

                Assert.Single(chunks);
                Assert.Equal(2, chunks[0].Length);
            }

            [Fact]
            public void SplitsIntoGroupsOfAtMostBatchSize()
            {
                var items = Enumerable.Range(0, 7).Select(i => CreateEventData($"{{\"i\":{i}}}")).ToArray();

                var chunks = AzureEventHubConnector.Chunk(items, 3, MaxBytes).ToArray();

                Assert.Equal(3, chunks.Length);
                Assert.Equal(3, chunks[0].Length);
                Assert.Equal(3, chunks[1].Length);
                Assert.Single(chunks[2]);
            }

            [Fact]
            public void BatchSizeOne_PutsEachItemInItsOwnChunk()
            {
                var items = Enumerable.Range(0, 3).Select(i => CreateEventData($"{{\"i\":{i}}}")).ToArray();

                var chunks = AzureEventHubConnector.Chunk(items, 1, MaxBytes).ToArray();

                Assert.Equal(3, chunks.Length);
                Assert.All(chunks, chunk => Assert.Single(chunk));
            }

            [Fact]
            public void PreservesItemOrderAcrossAndWithinChunks()
            {
                var items = Enumerable.Range(0, 5).Select(i => CreateEventData($"{{\"i\":{i}}}")).ToArray();

                var chunks = AzureEventHubConnector.Chunk(items, 2, MaxBytes).ToArray();

                var flattenedBodies = chunks.SelectMany(chunk => chunk).Select(GetBody).ToArray();
                var originalBodies = items.Select(GetBody).ToArray();
                Assert.Equal(originalBodies, flattenedBodies);
            }

            [Fact]
            public void SplitsEarlyWhenCombinedByteSizeWouldExceedMax()
            {
                // Two items whose combined message (wrapper + comma per record included) exactly reaches the max
                // stay in one chunk (the boundary is strictly-greater-than); a third forces a split before it's
                // added, even though the batchSize limit (10) was never reached by count.
                const int max = 10_000;
                var itemSize = (max - CombinedMessage.WrapperOverheadBytes) / 2 - 1;
                var item1 = CreateEventData(new string('a', itemSize));
                var item2 = CreateEventData(new string('b', itemSize));
                var item3 = CreateEventData(new string('c', itemSize));

                var chunks = AzureEventHubConnector.Chunk(new[] { item1, item2, item3 }, 10, max).ToArray();

                Assert.Equal(2, chunks.Length);
                Assert.Equal(2, chunks[0].Length);
                Assert.Single(chunks[1]);
            }

            [Fact]
            public void CombinedMessageOfAChunkNeverExceedsMax()
            {
                const int max = 5_000;
                var random = new Random(42);
                var items = Enumerable.Range(0, 300).Select(_ => CreateEventData(new string('x', random.Next(1, 900)))).ToArray();

                var chunks = AzureEventHubConnector.Chunk(items, 1000, max).ToArray();

                Assert.True(chunks.Length > 1);
                Assert.All(chunks, chunk => Assert.True(AzureEventHubConnector.CombineEventData(chunk).Body.Length <= max));
                Assert.Equal(items.Select(GetBody), chunks.SelectMany(c => c).Select(GetBody));
            }

            [Fact]
            public void BatchSizeAbove50IsHonoured()
            {
                var items = Enumerable.Range(0, 2000).Select(i => CreateEventData($"{{\"i\":{i}}}")).ToArray();

                var chunks = AzureEventHubConnector.Chunk(items, 500, MaxBytes).ToArray();

                Assert.Equal(4, chunks.Length);
                Assert.All(chunks, chunk => Assert.Equal(500, chunk.Length));
            }

            [Fact]
            public void SingleItemLargerThanMaxIsKeptAloneRatherThanDroppedOrSplit()
            {
                var oversized = CreateEventData(new string('x', MaxBytes + 1000));
                var normal = CreateEventData("{}");

                var chunks = AzureEventHubConnector.Chunk(new[] { oversized, normal }, 10, MaxBytes).ToArray();

                Assert.Equal(2, chunks.Length);
                Assert.Single(chunks[0]);
                Assert.Single(chunks[1]);
                Assert.Equal(GetBody(oversized), GetBody(chunks[0][0]));
            }
        }

        public class CombineEventDataTests
        {
            [Fact]
            public void WrapsBodiesInCountAndMessagesEnvelope()
            {
                var items = new[] { CreateEventData("{\"a\":1}"), CreateEventData("{\"b\":2}") };

                var combined = AzureEventHubConnector.CombineEventData(items);

                Assert.Equal("{\"count\":2,\"messages\":[{\"a\":1},{\"b\":2}]}", GetBody(combined));
            }

            [Fact]
            public void SingleItem_WrapsWithoutTrailingComma()
            {
                var items = new[] { CreateEventData("{\"a\":1}") };

                var combined = AzureEventHubConnector.CombineEventData(items);

                Assert.Equal("{\"count\":1,\"messages\":[{\"a\":1}]}", GetBody(combined));
            }

            [Fact]
            public void ConcatenatesRawBodiesVerbatimWithoutReparsing()
            {
                // Whitespace/formatting inside each body must survive untouched - proves the bodies are
                // string-concatenated as-is rather than deserialized and re-serialized.
                var items = new[] { CreateEventData("{\n  \"a\": 1\n}"), CreateEventData("{\"b\":2}") };

                var combined = AzureEventHubConnector.CombineEventData(items);

                Assert.Equal("{\"count\":2,\"messages\":[{\n  \"a\": 1\n},{\"b\":2}]}", GetBody(combined));
            }

            [Fact]
            public void ResultIsWellFormedJsonWithMatchingCountAndMessageArrayLength()
            {
                var items = new[]
                {
                    CreateEventData("{\"a\":1}"),
                    CreateEventData("{\"b\":2}"),
                    CreateEventData("{\"c\":3}"),
                };

                var combined = AzureEventHubConnector.CombineEventData(items);

                var parsed = JObject.Parse(GetBody(combined));
                Assert.Equal(3, (int)parsed["count"]);
                Assert.Equal(3, ((JArray)parsed["messages"]).Count);
            }
        }
    }
}
