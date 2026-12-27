using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Training;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace InfiniteGPU.Desktop.Services.Training;

/// <summary>Fingerprint the full dataset, but only stage this worker's rows, with no full-tensor copy.</summary>
internal static class TrainingTensorWriter
{
    internal static (TrainingTensor[] Tensors, string WorkloadSha256, int TotalSamples) Write(
        TrainingInputs? payload, string graphSha256, IReadOnlyList<NamedOnnxValue> inputs,
        IReadOnlyList<NamedOnnxValue> targets, TrainingRoundDto round, int shardIndex, int shardCount,
        CancellationToken token, IReadOnlySet<string>? sharedInputs = null)
    {
        if (!BitConverter.IsLittleEndian)
            throw new NotSupportedException("Training currently requires a little-endian device.");
        // A graph may define its scalar objective directly from the model's predictions.
        // The isolated worker checks the exact set of named inputs against the graph.
        if (inputs.Count == 0 || (long)inputs.Count + targets.Count > 4096)
            throw new InvalidDataException("A training job requires between 1 and 4096 input tensors.");

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Convert.FromHexString(graphSha256));
        var tensors = new TrainingTensor[checked(inputs.Count + targets.Count)];
        var totalSamples = 0;
        var sharedCount = 0;
        var index = 0;
        string? previous = null;
        foreach (var binding in inputs.Concat(targets).OrderBy(static x => x.Name, StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            var name = binding.Name;
            if (string.IsNullOrWhiteSpace(name) || name == previous || name.Length > 4096 || name.Contains('\0'))
                throw new InvalidDataException("Every training input must have a unique name.");
            previous = name;
            tensors[index++] = binding.Value switch
            {
                DenseTensor<float> data => Stage(data, TensorElementType.Float),
                DenseTensor<double> data => Stage(data, TensorElementType.Double),
                DenseTensor<long> data => Stage(data, TensorElementType.Int64),
                DenseTensor<int> data => Stage(data, TensorElementType.Int32),
                DenseTensor<short> data => Stage(data, TensorElementType.Int16),
                DenseTensor<byte> data => Stage(data, TensorElementType.UInt8),
                DenseTensor<sbyte> data => Stage(data, TensorElementType.Int8),
                DenseTensor<ushort> data => Stage(data, TensorElementType.UInt16),
                DenseTensor<uint> data => Stage(data, TensorElementType.UInt32),
                DenseTensor<ulong> data => Stage(data, TensorElementType.UInt64),
                DenseTensor<bool> data => Stage(data, TensorElementType.Bool),
                DenseTensor<Float16> data => Stage(data, TensorElementType.Float16),
                DenseTensor<BFloat16> data => Stage(data, TensorElementType.BFloat16),
                _ => throw new NotSupportedException("Only dense numeric training tensors are supported.")
            };

            TrainingTensor Stage<T>(DenseTensor<T> tensor, TensorElementType type) where T : unmanaged
            {
                bool shared = sharedInputs?.Contains(name) == true;
                if (tensor.Rank > 32 || !shared && (tensor.Rank == 0 || tensor.Dimensions[0] <= 0) || tensor.IsReversedStride ||
                    tensor.Buffer.IsEmpty || tensor.Length != tensor.Buffer.Length)
                    throw new InvalidDataException("Expected a contiguous training tensor with a declared role.");

                var shape = new long[tensor.Rank];
                var bytes = Encoding.UTF8.GetBytes(name);
                // Negative lengths cannot occur in the legacy format. Bind the
                // role to the dataset digest without changing ordinary jobs.
                if (shared) HashInt(hash, -1);
                HashInt(hash, bytes.Length);
                hash.AppendData(bytes);
                HashInt(hash, (int)type);
                HashInt(hash, tensor.Rank);
                for (var i = 0; i < shape.Length; ++i)
                {
                    if (tensor.Dimensions[i] <= 0)
                        throw new InvalidDataException("Empty dimensions are not supported.");
                    shape[i] = tensor.Dimensions[i];
                    HashInt(hash, tensor.Dimensions[i]);
                }
                if (shared)
                {
                    sharedCount++;
                    payload?.AddRows<T>(tensor.Buffer);
                }
                else
                {
                    if (totalSamples == 0) totalSamples = tensor.Dimensions[0];
                    if (tensor.Dimensions[0] != totalSamples)
                        throw new InvalidDataException("Training inputs and labels have different sample counts.");
                    var (offset, samples) = TrainingShardPlanner.ComputeRange(round, totalSamples, shardIndex, shardCount);
                    shape[0] = samples;
                    var rowSize = tensor.Buffer.Length / totalSamples;
                    int first = checked(offset * rowSize);
                    payload?.AddRows<T>(tensor.Buffer.Slice(first, checked(samples * rowSize)));
                }
                var source = tensor.Buffer.Span;
                for (var start = 0; start < source.Length;)
                {
                    token.ThrowIfCancellationRequested();
                    var length = Math.Min(source.Length - start, 64 * 1024);
                    hash.AppendData(MemoryMarshal.AsBytes(source.Slice(start, length)));
                    start += length;
                }
                return new TrainingTensor(name, (int)type, shape) { Shared = shared };
            }
        }
        if (totalSamples == 0 || sharedCount != (sharedInputs?.Count ?? 0))
            throw new InvalidDataException("Missing training examples or shared arguments.");
        return (tensors, Convert.ToHexString(hash.GetHashAndReset()), totalSamples);
    }

    private static void HashInt(IncrementalHash hash, int value)
    {
        Span<byte> bytes = stackalloc byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, value);
        hash.AppendData(bytes);
    }
}
