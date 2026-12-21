using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using InfiniteGPU.Contracts.Models;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace InfiniteGPU.Desktop.Services.Inference;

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
    internal static IReadOnlyList<NamedOnnxValue> Slice(IReadOnlyList<NamedOnnxValue> values, int index, int count)
    {
        if (count < 1 || index < 0 || index >= count) throw new ArgumentOutOfRangeException(nameof(index));
        if (count == 1) return values;
        if (values.Count == 0) throw new ArgumentException("No inputs were selected for slicing.", nameof(values));

        int? samples = null;
        var result = new NamedOnnxValue[values.Count];
        for (int i = 0; i < values.Count; i++)
        {
            var name = values[i].Name;
            result[i] = values[i].Value switch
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
        return result;

        NamedOnnxValue Take<T>(string name, Tensor<T> tensor)
        {
            if (tensor.Rank == 0 || tensor.Dimensions[0] < count ||
                tensor is not DenseTensor<T> dense || tensor.IsReversedStride)
                throw new InvalidDataException("A batch must contain at least one contiguous sample per shard.");
            var shape = tensor.Dimensions.ToArray();
            samples ??= shape[0];
            if (shape[0] != samples) throw new InvalidDataException("Inconsistent batch dimensions.");
            var range = TrainingShardPlanner.ComputeRange(samples.Value, index, count);
            int stride = dense.Buffer.Length / samples.Value;
            var slice = dense.Buffer.Slice(range.Offset * stride, range.Count * stride);
            shape[0] = range.Count;
            return NamedOnnxValue.CreateFromTensor(name, new DenseTensor<T>(slice, shape));
        }
    }
}
