using System.Diagnostics;
using System.Security.Cryptography;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Storage;

internal static class AdapterStreamCheck
{
    // An opt-in transfer across the managed array address limit. Produce zero-initialized
    // parameters on demand, so the test itself does not need a multi-gigabyte fixture.
    internal static async Task RunAsync(CancellationToken ct)
    {
        var config = new DecoderConfig
        {
            ModelType = "llama", HiddenSize = 16384, IntermediateSize = 32768, NumAttentionHeads = 128,
            NumKeyValueHeads = 64, NumHiddenLayers = 24, MaxPositionEmbeddings = 8192, VocabSize = 32768
        };
        var job = new StageDefinition(config, new(256, 64, AdapterRank: 512), new(0, 24));
        var layout = new AdapterCheckpoint(job);
        if (layout.Length <= Array.MaxLength) throw new InvalidDataException("Expected a large adapter.");
        using var source = new EmptyFactors(layout.HeaderMemory, layout.Length);
        using var sink = new CountingStream();
        long allocated = GC.GetTotalAllocatedBytes(true);
        var clock = Stopwatch.StartNew();
        var result = await layout.TransferAsync(source, sink, ct);
        clock.Stop();
        allocated = GC.GetTotalAllocatedBytes(true) - allocated;
        if (source.Position != layout.Length || sink.Length != layout.Length || result.Sha256.Length != 64 ||
            result.LayerHashes.Length != job.Layers.Count * SHA256.HashSizeInBytes || allocated >= 16L << 20)
            throw new InvalidDataException("Incomplete transfer or unbounded buffering.");
        using var reference = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] zeros = new byte[65536];
        for (long left = layout.GetBlock(0).Length; left > 0; left -= zeros.Length)
            reference.AppendData(zeros, 0, (int)Math.Min(left, zeros.Length));
        var expected = reference.GetHashAndReset();
        for (int i = 0; i < job.Layers.Count; i++)
            if (!CryptographicOperations.FixedTimeEquals(result.LayerHashes.AsSpan(i * expected.Length, expected.Length), expected))
                throw new InvalidDataException("Invalid layer checksum.");
        Console.WriteLine($"PASS {layout.Length} bytes, {job.Layers.Count} layers, {clock.Elapsed.TotalSeconds:F2}s, " +
            $"{allocated} allocated bytes and {Process.GetCurrentProcess().PeakWorkingSet64} peak RSS.");
    }

    private sealed class EmptyFactors(ReadOnlyMemory<byte> header, long length) : Stream
    {
        private long _position;
        public override long Length => length;
        public override long Position { get => _position; set => throw new NotSupportedException(); }
        public override bool CanRead => true;
        public override bool CanWrite => false;
        public override bool CanSeek => false;
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            int n = (int)Math.Min(buffer.Length, length - _position);
            buffer.Span[..n].Clear();
            if (_position < header.Length)
                header.Slice((int)_position, Math.Min(n, header.Length - (int)_position)).CopyTo(buffer);
            _position += n;
            return ValueTask.FromResult(n);
        }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() { }
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    private sealed class CountingStream : MemoryStream
    {
        private long _written;
        public override long Length => _written;
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            _written += buffer.Length;
            return ValueTask.CompletedTask;
        }
    }
}
