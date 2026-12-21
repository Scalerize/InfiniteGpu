using System;
using System.Collections.Generic;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace InfiniteGPU.Desktop.Services.Inference;

/// <summary>
/// A graph output may be an unmodified graph input. ORT can return a view of that
/// buffer. Hold the input pins through the last output copy, not just the native Run.
/// </summary>
internal sealed class PinnedInferenceInputs : IDisposable
{
    internal string[] Names { get; }
    internal FixedBufferOnnxValue[] Values { get; }

    internal PinnedInferenceInputs(IReadOnlyList<NamedOnnxValue> inputs)
    {
        Names = new string[inputs.Count];
        Values = new FixedBufferOnnxValue[inputs.Count];
        try
        {
            for (int i = 0; i < inputs.Count; ++i)
            {
                Names[i] = inputs[i].Name;
                Values[i] = inputs[i].Value switch
                {
                    Tensor<float> t => FixedBufferOnnxValue.CreateFromTensor(t),
                    Tensor<byte> t => FixedBufferOnnxValue.CreateFromTensor(t),
                    Tensor<sbyte> t => FixedBufferOnnxValue.CreateFromTensor(t),
                    Tensor<ushort> t => FixedBufferOnnxValue.CreateFromTensor(t),
                    Tensor<short> t => FixedBufferOnnxValue.CreateFromTensor(t),
                    Tensor<int> t => FixedBufferOnnxValue.CreateFromTensor(t),
                    Tensor<long> t => FixedBufferOnnxValue.CreateFromTensor(t),
                    Tensor<bool> t => FixedBufferOnnxValue.CreateFromTensor(t),
                    Tensor<Float16> t => FixedBufferOnnxValue.CreateFromTensor(t),
                    Tensor<double> t => FixedBufferOnnxValue.CreateFromTensor(t),
                    Tensor<uint> t => FixedBufferOnnxValue.CreateFromTensor(t),
                    Tensor<ulong> t => FixedBufferOnnxValue.CreateFromTensor(t),
                    Tensor<BFloat16> t => FixedBufferOnnxValue.CreateFromTensor(t),
                    _ => throw new NotSupportedException("A fixed-width ONNX tensor is required.")
                };
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        foreach (var value in Values) value?.Dispose();
    }
}
