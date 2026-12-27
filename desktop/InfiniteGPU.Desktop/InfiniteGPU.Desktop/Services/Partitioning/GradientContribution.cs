using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Desktop.Services.Inference;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace InfiniteGPU.Desktop.Services.Partitioning;

/// <summary>One scalar mean and gradients in manifest order. The envelope contains
/// no model parameters. Keep only the accumulator and one verified IGT in memory.</summary>
internal sealed class GradientContribution
{
    private readonly SgdMicroBatchDto _batch;
    private readonly int _rank, _count, _elements;
    private readonly byte[] _layout;
    private readonly float[][] _ports;
    private int _merged;

    internal GradientContribution(SgdMicroBatchDto batch, int rank, int count,
        IReadOnlyList<string> ports, IReadOnlyList<OnnxInferenceOutput> outputs)
    {
        if (!BitConverter.IsLittleEndian || batch.PlanId == Guid.Empty || !TrainingShardPlanner.IsDigest(batch.Version) ||
            count is < 2 or > MicroBatches.Maximum || count > batch.Samples || rank < 0 || rank >= count ||
            batch.Prior == null || batch.Prior.Length != (rank == count - 1 ? rank : 0) ||
            ports.Count is < 2 or > 1024 || ports.Count != outputs.Count)
            throw Invalid();
        _batch = batch;
        _rank = rank;
        _count = count;
        _ports = new float[ports.Count][];
        var named = outputs.ToDictionary(o => o.Name, StringComparer.Ordinal);
        using var description = new MemoryStream();
        using var writer = new BinaryWriter(description, Encoding.UTF8, leaveOpen: true);
        for (int i = 0; i < ports.Count; i++)
        {
            if (!named.Remove(ports[i], out var output) || output is not
                { ElementType: "float32", Dimensions: { } shape, Data: float[] { Length: > 0 } data } ||
                i == 0 && shape.Length != 0 || TensorCodec.Count(shape) != data.Length) throw Invalid();
            _ports[i] = data;
            _elements = checked(_elements + data.Length);
            writer.Write(ports[i]);
            writer.Write(shape.Length);
            foreach (int d in shape) writer.Write(d);
        }
        writer.Flush();
        _layout = SHA256.HashData(description.GetBuffer().AsSpan(0, checked((int)description.Length)));
        if (SgdMicroBatchDto.WireBytes((long)_elements * sizeof(float)) > batch.MaxBytes)
            throw new InvalidDataException("The gradient contribution exceeds its input budget.");
    }

    private void WriteHeader(Span<byte> buffer, int rank)
    {
        var (offset, rows) = TrainingShardPlanner.ComputeRange(_batch.Samples, rank, _count);
        "IGSGD001"u8.CopyTo(buffer);
        BinaryPrimitives.WriteInt32LittleEndian(buffer[8..], rank);
        BinaryPrimitives.WriteInt32LittleEndian(buffer[12..], _count);
        BinaryPrimitives.WriteInt32LittleEndian(buffer[16..], offset);
        BinaryPrimitives.WriteInt32LittleEndian(buffer[20..], rows);
        Convert.FromHexString(_batch.Version).CopyTo(buffer[24..56]);
        _layout.CopyTo(buffer[56..]);
    }

    internal OnnxInferenceOutput Pack(CancellationToken token)
    {
        if (_rank == _count - 1) throw Invalid();
        byte[] bytes = GC.AllocateUninitializedArray<byte>(SgdMicroBatchDto.HeaderBytes + _elements * sizeof(float));
        WriteHeader(bytes, _rank);
        var target = MemoryMarshal.Cast<byte, float>(bytes.AsSpan(SgdMicroBatchDto.HeaderBytes));
        foreach (var values in _ports)
        {
            token.ThrowIfCancellationRequested();
            for (int i = 0; i < values.Length; i++)
            {
                if (!float.IsFinite(values[i])) throw Invalid();
                target[i] = values[i];
            }
            target = target[values.Length..];
        }
        return new(SgdMicroBatchDto.Output, "uint8", [bytes.Length], bytes);
    }

    // Receive in rank order, irrespective of how quickly each PC completed.
    // The local arrays are mutated only after all remote layouts and values pass.
    internal async Task MergeAsync(Guid task, Func<string, int, CancellationToken, Task<byte[]>> download,
        CancellationToken token)
    {
        if (_rank != _count - 1 || Interlocked.Exchange(ref _merged, 1) != 0) throw Invalid();
        var seen = new HashSet<Guid>();
        foreach (var item in _batch.Prior)
            if (item == null || item.SubtaskId == Guid.Empty || !seen.Add(item.SubtaskId) ||
                !TrainingShardPlanner.IsDigest(item.Sha256) ||
                !ArtifactReference.IsFor(item.FileUrl, task, item.SubtaskId, TaskUploadFileType.Output, SgdMicroBatchDto.Output, "igt"))
                throw Invalid();
        var sum = new double[_elements];
        int length = SgdMicroBatchDto.HeaderBytes + _elements * sizeof(float);
        for (int rank = 0; rank < _rank; rank++)
        {
            token.ThrowIfCancellationRequested();
            var item = _batch.Prior[rank];
            var bytes = await download(item.FileUrl, length + SgdMicroBatchDto.TensorHeaderBytes, token).ConfigureAwait(false);
            TensorCodec.Verify(bytes, item.Sha256);
            var received = TensorCodec.DecodeOwned(SgdMicroBatchDto.Output, bytes);
            if (received.Value is not DenseTensor<byte> part || part.Rank != 1 || part.Length != length)
                throw Invalid();
            Accumulate(part.Buffer.Span, rank, sum, token);
        }
        int rows = TrainingShardPlanner.ComputeRange(_batch.Samples, _rank, _count).Count;
        int offset = 0;
        foreach (var values in _ports)
        {
            for (int i = 0; i < values.Length; i++)
            {
                if ((i & 16383) == 0) token.ThrowIfCancellationRequested();
                float value = (float)((sum[offset] + (double)values[i] * rows) / _batch.Samples);
                if (!float.IsFinite(value)) throw Invalid();
                sum[offset++] = value;
            }
        }
        // A bad value on the final PC must leave all local outputs untouched.
        token.ThrowIfCancellationRequested();
        offset = 0;
        foreach (var values in _ports)
            for (int i = 0; i < values.Length; i++) values[i] = (float)sum[offset++];
    }

    private void Accumulate(ReadOnlySpan<byte> bytes, int rank, double[] sum, CancellationToken token)
    {
        Span<byte> expected = stackalloc byte[SgdMicroBatchDto.HeaderBytes];
        WriteHeader(expected, rank);
        if (!bytes.StartsWith(expected)) throw Invalid();
        var values = MemoryMarshal.Cast<byte, float>(bytes[expected.Length..]);
        int rows = TrainingShardPlanner.ComputeRange(_batch.Samples, rank, _count).Count;
        for (int i = 0; i < sum.Length; i++)
        {
            if ((i & 16383) == 0) token.ThrowIfCancellationRequested();
            if (!float.IsFinite(values[i])) throw Invalid();
            sum[i] += (double)values[i] * rows;
        }
    }

    private static InvalidDataException Invalid() =>
        new("Invalid gradient contribution, rank, parameter layout or parameter version.");
}
