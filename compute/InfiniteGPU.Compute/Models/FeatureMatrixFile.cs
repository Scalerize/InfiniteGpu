using System.Security.Cryptography;
using System.Text.Json;

namespace InfiniteGPU.Compute.Models;

/// <summary>Validate the isolated worker's numeric rows and hash the exact file in one bounded pass.</summary>
public readonly record struct FeatureMatrixFile(int Rows, int Width, long Bytes, string Sha256)
{
    // Match the desktop's inline JSON-string budget, including enclosing quotation marks.
    public const int InlineBytes = 240000;
    public const int ChunkBytes = 64 << 10;
    // Include the worst-case JSON document index for a small inline result and the pipe copy.
    public const long WorkspaceBytes = 32L * InlineBytes + 2L * ChunkBytes;

    public static bool Supports(string task) =>
        task is "audio-feature-extraction" or "image-feature-extraction" or "video-feature-extraction";

    // A round-trip FP32 number, separator and both row delimiters fit within 24 bytes.
    public static bool AlwaysInline(long elements) => elements is > 0 and <= (InlineBytes - 2) / 24;

    // At most a single additional row needs a contiguous copy when it exceeds one chunk.
    public static long Workspace(long elements, int width, int liveCopies)
    {
        if (elements < 1 || width < 1 || liveCopies < 1)
            throw new InvalidDataException("Invalid feature matrix dimensions.");
        checked
        {
            if (AlwaysInline(elements)) return 64L * elements;
            long writer = Math.Min(WorkspaceBytes, 64L * elements + 2L * ChunkBytes);
            return writer + (liveCopies * elements + width) * sizeof(float);
        }
    }

    public static async Task<FeatureMatrixFile> InspectAsync(Stream input, long maximumBytes, CancellationToken ct)
    {
        if (maximumBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maximumBytes));
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[ChunkBytes];
        var matrix = new MatrixReader();
        long bytes = 0;
        int remaining = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (remaining == buffer.Length) throw new InvalidDataException("Invalid feature token.");
            int count = await input.ReadAsync(buffer.AsMemory(remaining), ct).ConfigureAwait(false);
            if (count > maximumBytes - bytes) throw new InvalidDataException("Features exceed MaxOutputMiB.");
            hash.AppendData(buffer, remaining, count);
            bytes += count;
            int length = remaining + count;
            int read = matrix.Consume(buffer.AsSpan(0, length), count == 0);
            remaining = length - read;
            if (count == 0) break;
            if (remaining > 0) buffer.AsSpan(read, remaining).CopyTo(buffer);
        }
        ct.ThrowIfCancellationRequested();
        if (remaining != 0 || !matrix.Complete) throw new InvalidDataException("Incomplete features.");
        return new(matrix.Rows, matrix.Width, bytes, Convert.ToHexString(hash.GetHashAndReset()));
    }

    private sealed class MatrixReader
    {
        private JsonReaderState _state;
        private int _values;
        internal int Rows { get; private set; }
        internal int Width { get; private set; }
        internal bool Complete { get; private set; }

        internal int Consume(ReadOnlySpan<byte> bytes, bool final)
        {
            var reader = new Utf8JsonReader(bytes, final, _state);
            while (reader.Read())
            {
                switch (reader.TokenType, reader.CurrentDepth)
                {
                    case (JsonTokenType.StartArray, 0 or 1):
                        break;
                    case (JsonTokenType.Number, 2) when reader.TryGetSingle(out float value) && float.IsFinite(value):
                        _values = checked(_values + 1);
                        break;
                    case (JsonTokenType.EndArray, 1) when _values > 0 && (Rows == 0 || Width == _values):
                        Width = _values;
                        Rows = checked(Rows + 1);
                        _values = 0;
                        break;
                    case (JsonTokenType.EndArray, 0) when Rows > 0:
                        Complete = true;
                        break;
                    default: throw new InvalidDataException("Invalid feature matrix.");
                }
            }
            _state = reader.CurrentState;
            return checked((int)reader.BytesConsumed);
        }
    }
}
