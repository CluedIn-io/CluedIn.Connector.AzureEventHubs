using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace CluedIn.Connector.AzureEventHub
{
    // Packing records into combined Event Hub messages, wrapped as { "count": N, "messages": [ ... ] }.
    internal static class CombinedMessage
    {
        // Upper bound on the bytes the wrapper adds besides the records themselves:
        // {"count":NNNN,"messages":[ ... ]} is 28 bytes for a count of up to 4 digits.
        internal const int WrapperOverheadBytes = 32;

        // Splits items, in order, into groups of at most batchSize items whose combined message (wrapper and the
        // comma between records included) is at most maxMessageBytes. A single item that is bigger than
        // maxMessageBytes on its own still gets its own group rather than being dropped or split.
        internal static IEnumerable<List<T>> Chunk<T>(IReadOnlyList<T> items, int batchSize, int maxMessageBytes, Func<T, int> getSize)
        {
            if (batchSize < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(batchSize));
            }

            var chunk = new List<T>(Math.Min(batchSize, items.Count));
            var chunkBytes = WrapperOverheadBytes;

            foreach (var item in items)
            {
                // +1 for the comma that separates it from the previous record.
                var itemBytes = getSize(item) + 1;

                if (chunk.Count > 0 && (chunk.Count >= batchSize || chunkBytes + itemBytes > maxMessageBytes))
                {
                    yield return chunk;
                    chunk = new List<T>(Math.Min(batchSize, items.Count));
                    chunkBytes = WrapperOverheadBytes;
                }

                chunk.Add(item);
                chunkBytes += itemBytes;
            }

            if (chunk.Count > 0)
            {
                yield return chunk;
            }
        }

        // Concatenates already-serialized JSON bodies into one wrapped body, without re-parsing them.
        internal static byte[] Combine(IReadOnlyList<ReadOnlyMemory<byte>> bodies)
        {
            using var stream = new MemoryStream();

            Write(stream, "{\"count\":" + bodies.Count + ",\"messages\":[");

            for (var i = 0; i < bodies.Count; i++)
            {
                if (i > 0)
                {
                    stream.WriteByte((byte)',');
                }

                stream.Write(bodies[i].Span);
            }

            Write(stream, "]}");

            return stream.ToArray();
        }

        private static void Write(Stream stream, string text)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            stream.Write(bytes, 0, bytes.Length);
        }
    }
}
