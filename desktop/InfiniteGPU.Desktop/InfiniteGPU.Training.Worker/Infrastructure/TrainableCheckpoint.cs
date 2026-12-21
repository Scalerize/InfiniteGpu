using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.Training.Infrastructure;

/// <summary>
/// A worker returns only its trainable FP32 vector. The aggregator never opens a worker-provided native
/// checkpoint and reconstructs the full model from the original frozen weights. The vector order is bound
/// to the ORT training and optimizer graphs, the source checkpoint and this shard.
/// </summary>
internal static class TrainableCheckpoint
{
    private static ReadOnlySpan<byte> Magic => "IGPUFP01"u8;
    private static ReadOnlySpan<byte> GlobalMagic => "IGPUGA01"u8;

    public static void Write(string path, TrainingJob job, ReadOnlySpan<float> values)
    {
        if (!BitConverter.IsLittleEndian) throw new PlatformNotSupportedException();
        if ((long)values.Length * sizeof(float) + TrainingCheckpointEncoding.HeaderBytes > Array.MaxLength)
            throw new NotSupportedException("The trainable parameter vector exceeds the supported artifact size.");

        using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        Span<byte> header = stackalloc byte[TrainingCheckpointEncoding.HeaderBytes];
        var global = job.ShardIndex == -1;
        WriteHeader(header, values.Length, global ? job.Round.Index : job.ShardIndex, job.GraphSha256, job.SourceSha256, global);
        output.Write(header);
        output.Write(MemoryMarshal.AsBytes(values));
    }

    private static void WriteHeader(Span<byte> header, int count, int index, string graph, string source, bool global = false)
    {
        (global ? GlobalMagic : Magic).CopyTo(header);
        BinaryPrimitives.WriteInt32LittleEndian(header[8..], count);
        BinaryPrimitives.WriteInt32LittleEndian(header[12..], index);
        Convert.FromHexString(graph).CopyTo(header[16..48]);
        Convert.FromHexString(source).CopyTo(header[48..80]);
    }

    internal static void ReadGlobal(string path, TrainingJob job, Span<float> destination, CancellationToken token)
    {
        if (!BitConverter.IsLittleEndian) throw new PlatformNotSupportedException();
        if (job.Round.ParameterParentSha256 is not { } parent || job.Round.Index < 1)
            throw new InvalidDataException("A global vector must follow a committed training update.");
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 1, FileOptions.SequentialScan);
        Span<byte> header = stackalloc byte[TrainingCheckpointEncoding.HeaderBytes];
        Span<byte> expected = stackalloc byte[TrainingCheckpointEncoding.HeaderBytes];
        input.ReadExactly(header);
        WriteHeader(expected, destination.Length, job.Round.Index - 1, job.GraphSha256, parent, global: true);
        if (input.Length != (long)destination.Length * sizeof(float) + header.Length || !header.SequenceEqual(expected))
            throw new InvalidDataException("Global vector header or length mismatch.");
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(header);
        while (!destination.IsEmpty)
        {
            token.ThrowIfCancellationRequested();
            var chunk = destination[..Math.Min(16_384, destination.Length)];
            var bytes = MemoryMarshal.AsBytes(chunk);
            input.ReadExactly(bytes);
            hash.AppendData(bytes);
            foreach (var value in chunk)
                if (!float.IsFinite(value)) throw new ArithmeticException("Non-finite global parameter.");
            destination = destination[chunk.Length..];
        }
        if (!Convert.ToHexString(hash.GetHashAndReset()).Equals(job.SourceSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Global vector digest mismatch.");
    }

    public static void Merge(string workspace, TrainingJob job, Span<float> destination,
        Action<int> progress, CancellationToken token)
    {
        if (!BitConverter.IsLittleEndian) throw new PlatformNotSupportedException();
        if (destination.IsEmpty) throw new InvalidDataException("No trainable parameters.");
        var workers = job.Round.Workers;
        var (samples, _, _, _) = TrainingBarrier.ValidateCohort(job.Round, job.ShardCount,
            job.BatchSize, job.GradientAccumulationSteps, workers);
        var expectedBytes = (long)destination.Length * sizeof(float) + TrainingCheckpointEncoding.HeaderBytes;
        if (workers[0].CheckpointBytes != expectedBytes)
            throw new InvalidDataException("Checkpoint size does not match the model's parameter count.");

        var sources = new FileStream[workers.Count];
        var hashes = new IncrementalHash[workers.Count];
        // Accumulate in double precision while bounding scratch memory independently of total parameter count.
        const int block = 16_384;
        var scratch = ArrayPool<float>.Shared.Rent(Math.Min(destination.Length, block));
        var accumulator = ArrayPool<double>.Shared.Rent(Math.Min(destination.Length, block));
        try
        {
            Span<byte> header = stackalloc byte[TrainingCheckpointEncoding.HeaderBytes];
            Span<byte> expectedHeader = stackalloc byte[TrainingCheckpointEncoding.HeaderBytes];
            for (var i = 0; i < workers.Count; ++i)
            {
                token.ThrowIfCancellationRequested();
                var input = sources[i] = new FileStream(Path.Combine(workspace, TrainingFiles.Shard(i)),
                    FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 1, FileOptions.SequentialScan);
                input.ReadExactly(header);
                WriteHeader(expectedHeader, destination.Length, i, job.GraphSha256, job.SourceSha256);
                if (input.Length != expectedBytes || !header.SequenceEqual(expectedHeader))
                    throw new InvalidDataException("Invalid checkpoint vector header.");
                hashes[i] = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                hashes[i].AppendData(header);
            }

            var previous = 5;
            for (var offset = 0; offset < destination.Length;)
            {
                var length = Math.Min(block, destination.Length - offset);
                var values = scratch.AsSpan(0, length);
                var bytes = MemoryMarshal.AsBytes(values);
                var sums = accumulator.AsSpan(0, length);
                sums.Clear();
                for (var worker = 0; worker < workers.Count; ++worker)
                {
                    token.ThrowIfCancellationRequested();
                    sources[worker].ReadExactly(bytes);
                    hashes[worker].AppendData(bytes);
                    var weight = (double)workers[worker].SampleCount;
                    for (var p = 0; p < length; ++p)
                        sums[p] += values[p] * weight;
                }
                for (var p = 0; p < length; ++p)
                {
                    var value = (float)(sums[p] / samples);
                    if (!float.IsFinite(value)) throw new ArithmeticException("Non-finite aggregated parameter.");
                    destination[offset + p] = value;
                }
                offset += length;
                var percent = 5 + (int)(75L * offset / destination.Length);
                if (percent > previous) progress(previous = percent);
            }
            for (var i = 0; i < workers.Count; ++i)
            {
                var hash = Convert.ToHexString(hashes[i].GetHashAndReset());
                if (!hash.Equals(workers[i].CheckpointSha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Worker checkpoint digest mismatch.");
            }
        }
        finally
        {
            ArrayPool<float>.Shared.Return(scratch, clearArray: true);
            ArrayPool<double>.Shared.Return(accumulator, clearArray: true);
            foreach (var item in hashes) item?.Dispose();
            foreach (var stream in sources) stream?.Dispose();
        }
    }
}
