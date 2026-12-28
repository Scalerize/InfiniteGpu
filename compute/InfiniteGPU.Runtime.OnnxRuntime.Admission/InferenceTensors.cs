using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using InfiniteGPU.Contracts.Models;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace InfiniteGPU.Runtime.OnnxRuntime.Admission;

internal static class InferenceTensors
{
    // Ort owns result buffers until the result set is disposed. Make exactly one managed
    // copy, preserving both the element representation and rank (including rank zero).
    internal static OnnxInferenceOutput Copy(NamedOnnxValue value, int remainingBytes)
    {
        return value.Value switch
        {
            Tensor<float> t => Read(t, "float32"),
            Tensor<byte> t => Read(t, "uint8"),
            Tensor<sbyte> t => Read(t, "int8"),
            Tensor<ushort> t => Read(t, "uint16"),
            Tensor<short> t => Read(t, "int16"),
            Tensor<int> t => Read(t, "int32"),
            Tensor<long> t => Read(t, "int64"),
            Tensor<bool> t => Read(t, "bool"),
            Tensor<Float16> t => Read(t, "float16"),
            Tensor<double> t => Read(t, "float64"),
            Tensor<uint> t => Read(t, "uint32"),
            Tensor<ulong> t => Read(t, "uint64"),
            Tensor<BFloat16> t => Read(t, "bfloat16"),
            _ => throw new NotSupportedException("A fixed-width ONNX tensor is required.")
        };

        OnnxInferenceOutput Read<T>(Tensor<T> tensor, string type) where T : unmanaged
        {
            if (tensor.IsReversedStride || tensor.Length > remainingBytes / System.Runtime.CompilerServices.Unsafe.SizeOf<T>())
                throw TensorCodec.Oversize();
            return new(value.Name, type, tensor.Dimensions.ToArray(),
                tensor is DenseTensor<T> dense ? dense.Buffer.ToArray() : tensor.ToArray());
        }
    }

    /// <summary>Slice only the proven sample-wise input names, never a previous stage's outputs.</summary>
    internal static IReadOnlyList<NamedOnnxValue> Slice(IReadOnlyList<NamedOnnxValue> values, int index, int count,
        IReadOnlyList<string>? names = null)
    {
        if (count < 1 || index < 0 || index >= count) throw new ArgumentOutOfRangeException(nameof(index));
        if (count == 1) return values;
        if (values.Count == 0) throw new ArgumentException("No inputs were selected for slicing.", nameof(values));

        var batch = new Batch(index, count, names);
        var actual = values.Select(v => v.Name).ToHashSet(StringComparer.Ordinal);
        if (actual.Count != values.Count) throw new InvalidDataException("A batch contains duplicate inputs.");
        var result = new NamedOnnxValue[values.Count];
        for (int i = 0; i < values.Count; i++)
            result[i] = batch.Selected(values[i].Name) ? batch.Take(values[i]) : values[i];
        batch.Verify(actual);
        return result;
    }

    // Shared by full buffers and remote NPY rows. Validate original sample
    // counts, even when two different leading dimensions produce equal shards.
    internal sealed class Batch
    {
        private readonly int _index, _count;
        private readonly HashSet<string>? _selected;
        private int? _samples;

        internal Batch(int index, int count, IReadOnlyList<string>? names)
        {
            if (count < 2 || index < 0 || index >= count) throw new ArgumentOutOfRangeException(nameof(index));
            _index = index;
            _count = count;
            // An absent or empty selector is the original all-feeds contract.
            _selected = names is { Count: > 0 } ? names.ToHashSet(StringComparer.Ordinal) : null;
            if (_selected != null && _selected.Count != names!.Count) throw Selector();
        }

        internal bool Selected(string name) => _selected?.Contains(name) ?? true;

        internal void Verify(HashSet<string> actual)
        {
            if (_samples == null || _selected != null && !_selected.IsSubsetOf(actual)) throw Selector();
        }

        private static InvalidDataException Selector() =>
            new("A microbatch selector must identify unique inputs of this stage.");

        internal (int Offset, int Count) Rows(int samples)
        {
            if (samples < _count) throw Empty();
            _samples ??= samples;
            if (samples != _samples) throw new InvalidDataException("Inconsistent batch dimensions.");
            return TrainingShardPlanner.ComputeRange(samples, _index, _count);
        }

        private static InvalidDataException Empty() =>
            new("A batch must contain at least one contiguous sample per shard.");

        internal NamedOnnxValue Take(NamedOnnxValue value)
        {
            string name = value.Name;
            return value.Value switch
            {
                Tensor<float> t => Take(name, t),
                Tensor<byte> t => Take(name, t),
                Tensor<sbyte> t => Take(name, t),
                Tensor<ushort> t => Take(name, t),
                Tensor<short> t => Take(name, t),
                Tensor<int> t => Take(name, t),
                Tensor<long> t => Take(name, t),
                Tensor<bool> t => Take(name, t),
                Tensor<Float16> t => Take(name, t),
                Tensor<double> t => Take(name, t),
                Tensor<uint> t => Take(name, t),
                Tensor<ulong> t => Take(name, t),
                Tensor<BFloat16> t => Take(name, t),
                _ => throw new NotSupportedException("Unsupported batched tensor type.")
            };
        }

        private NamedOnnxValue Take<T>(string name, Tensor<T> tensor)
        {
            if (tensor.Rank == 0 || tensor is not DenseTensor<T> dense || tensor.IsReversedStride) throw Empty();
            var shape = tensor.Dimensions.ToArray();
            var range = Rows(shape[0]);
            int stride = dense.Buffer.Length / shape[0];
            var slice = dense.Buffer.Slice(range.Offset * stride, range.Count * stride);
            shape[0] = range.Count;
            return NamedOnnxValue.CreateFromTensor(name, new DenseTensor<T>(slice, shape));
        }
    }
}
