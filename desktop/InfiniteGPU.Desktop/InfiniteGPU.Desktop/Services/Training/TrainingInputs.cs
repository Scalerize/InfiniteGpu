using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Training;

namespace InfiniteGPU.Desktop.Services.Training;

/// <summary>Parent-owned, ordered payloads. Storage locators and download delegates never cross the boundary.</summary>
internal sealed class TrainingInputs
{
    private readonly record struct Part(long Length, Func<Stream, CancellationToken, Task>? Copy);
    private readonly List<Part> _parts = [];
    private readonly long _limit;
    internal string GraphSha256 { get; }

    internal TrainingInputs(byte[] model, byte[] optimizer, TrainingWorkerPool? pool)
    {
        _limit = pool?.ArtifactByteLimit ?? Array.MaxLength;
        _parts.Add(Resident(model));
        _parts.Add(Resident(optimizer));
        Span<byte> pair = stackalloc byte[64];
        SHA256.HashData(model, pair[..32]);
        SHA256.HashData(optimizer, pair[32..]);
        GraphSha256 = Convert.ToHexString(SHA256.HashData(pair));
    }

    internal string SetSource(byte[] checkpoint, string? expected, byte[] evaluation, TrainingRoundDto round,
        Func<string, CancellationToken, Task<byte[]>>? download)
    {
        if (_parts.Count != 2) throw new InvalidOperationException("The training source is already set.");
        _parts.Add(Resident(checkpoint));
        string digest = Convert.ToHexString(SHA256.HashData(checkpoint));
        if (expected is not null && !SameDigest(digest, expected)) throw new InvalidDataException("Stale training checkpoint.");
        _parts.Add(evaluation.Length == 0 ? default : Resident(evaluation));
        _parts.Add(round is { ParameterParentSha256: not null, BaseCheckpoint: { } basis }
            ? Remote(basis.FileUrl, basis.Bytes, basis.Sha256, download) : default);
        return digest;
    }

    internal void AddShard(string location, TrainingCheckpointReportDto report,
        Func<string, CancellationToken, Task<byte[]>> download) =>
        _parts.Add(Remote(location, report.CheckpointBytes, report.CheckpointSha256, download));

    internal void AddRows<T>(ReadOnlyMemory<T> rows) where T : unmanaged
    {
        long size = checked((long)rows.Length * Unsafe.SizeOf<T>());
        _parts.Add(new Part(size, (output, token) => WriteRowsAsync(output, rows, token)));
    }

    internal void AddGradients(IReadOnlyList<ReadOnlyMemory<float>> gradients, int elements) =>
        _parts.Add(new Part(checked((long)elements * sizeof(float)), async (output, token) =>
        {
            foreach (var values in gradients)
                await WriteRowsAsync(output, values, token).ConfigureAwait(false);
        }));

    internal TrainingRequest Request(TrainingJob job, bool keepAlive, string? cachedBase)
    {
        var lengths = new long[_parts.Count];
        for (int i = 0; i < lengths.Length; i++) lengths[i] = _parts[i].Length;
        if (job.Round.BaseCheckpoint is { } basis)
        {
            if (SameDigest(cachedBase, basis.Sha256)) lengths[4] = 0;
            // Redact the private download reference at the transport boundary itself.
            var round = job.Round with { BaseCheckpoint = basis with { FileUrl = TrainingFiles.Basis } };
            job = job with { Round = round };
        }
        return new TrainingRequest(Guid.NewGuid(), job, keepAlive, lengths);
    }

    internal async Task SendAsync(Stream output, TrainingRequest request, CancellationToken token,
        Action? startPart = null)
    {
        if (_parts.Count != request.InputBytes.Length) throw new InvalidDataException("Missing training inputs.");
        for (int i = 0; i < _parts.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            if (request.InputBytes[i] == 0) continue;
            var part = _parts[i];
            if (part.Copy is null || request.InputBytes[i] != part.Length)
                throw new InvalidDataException("Unexpected training input length.");
            startPart?.Invoke();
            await part.Copy(output, token).ConfigureAwait(false);
        }
        await output.FlushAsync(token).ConfigureAwait(false);
    }

    internal async Task<TrainingCheckpoint> ReceiveAsync(Stream input, TrainingJob job,
        TrainingCheckpointReportDto report, CancellationToken token)
    {
        CheckArtifact(report.CheckpointBytes);
        if (report.TotalSampleCount != job.TotalSamples ||
            !SameDigest(report.SourceSha256, job.SourceSha256) || !SameDigest(report.GraphSha256, job.GraphSha256) ||
            !SameDigest(report.WorkloadSha256, job.WorkloadSha256))
            throw new InvalidDataException("Inconsistent training output.");
        if (job.Step != null)
        {
            TrainingBarrier.ValidateStep(job.Round, report);
            if (report.MeanLoss != job.Step.Loss)
                throw new InvalidDataException("A gradient update returned an unexpected loss.");
        }
        else if (job.ShardIndex == -1)
            TrainingBarrier.ValidateAggregate(job.Round, job.ShardCount, job.BatchSize, job.GradientAccumulationSteps, report);
        else TrainingBarrier.ValidateWorker(job.Round, job.ShardIndex, job.ShardCount,
            job.BatchSize, job.GradientAccumulationSteps, report);

        // Allocate the single result only after validating identity, report, shape, bounds and progress.
        // Never interpret worker bytes as a file name or ask the host to open a child-owned path.
        var bytes = GC.AllocateUninitializedArray<byte>(checked((int)report.CheckpointBytes));
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        for (int at = 0; at < bytes.Length;)
        {
            token.ThrowIfCancellationRequested();
            int length = Math.Min(TrainingWire.FragmentBytes, bytes.Length - at);
            await input.ReadExactlyAsync(bytes.AsMemory(at, length), token).ConfigureAwait(false);
            hash.AppendData(bytes, at, length);
            at += length;
        }
        if (!SameDigest(Convert.ToHexString(hash.GetHashAndReset()), report.CheckpointSha256))
            throw new InvalidDataException("Worker checkpoint digest mismatch.");
        if (job.Step != null && report.Encoding == TrainingCheckpointEncoding.GlobalParameters &&
            report.TrainableSha256 is { } digest &&
            !SameDigest(Convert.ToHexString(SHA256.HashData(bytes.AsSpan(TrainingCheckpointEncoding.HeaderBytes))), digest))
            throw new InvalidDataException("Worker trainable parameter digest mismatch.");
        return new TrainingCheckpoint(bytes, report);
    }

    private Part Resident(byte[] data)
    {
        CheckArtifact(data.LongLength);
        return new Part(data.LongLength, (output, token) => TrainingWire.WritePayloadAsync(output, data, token));
    }

    private Part Remote(string location, long length, string digest,
        Func<string, CancellationToken, Task<byte[]>>? download)
    {
        CheckArtifact(length);
        return new Part(length, async (output, token) =>
        {
            if (download is null) throw new InvalidDataException("A cold worker needs the immutable base checkpoint.");
            var bytes = await download(location, token).ConfigureAwait(false);
            if (bytes.LongLength != length || !SameDigest(Convert.ToHexString(SHA256.HashData(bytes)), digest))
                throw new InvalidDataException("The selected checkpoint does not match the worker report.");
            await TrainingWire.WritePayloadAsync(output, bytes, token).ConfigureAwait(false);
        });
    }

    private static async Task WriteRowsAsync<T>(Stream output, ReadOnlyMemory<T> rows, CancellationToken token)
        where T : unmanaged
    {
        int elements = TrainingWire.FragmentBytes / Unsafe.SizeOf<T>();
        byte[] buffer = ArrayPool<byte>.Shared.Rent(TrainingWire.FragmentBytes);
        try
        {
            while (!rows.IsEmpty)
            {
                token.ThrowIfCancellationRequested();
                int count = Math.Min(rows.Length, elements);
                MemoryMarshal.AsBytes(rows.Span[..count]).CopyTo(buffer);
                await output.WriteAsync(buffer.AsMemory(0, count * Unsafe.SizeOf<T>()), token).ConfigureAwait(false);
                rows = rows[count..];
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }

    private void CheckArtifact(long length)
    {
        if (length < 1 || length > _limit) throw new InvalidDataException("Missing or oversized training artifact.");
    }

    private static bool SameDigest(string? left, string right) =>
        string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
}
