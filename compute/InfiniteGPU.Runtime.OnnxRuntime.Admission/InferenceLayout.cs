using System;
using System.Collections.Generic;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace InfiniteGPU.Runtime.OnnxRuntime.Admission;

/// <summary>Shape-specialized session key. Never captures a tensor or pins it during compilation.</summary>
internal sealed class InferenceLayout
{
    private readonly Port[] _ports;

    internal InferenceLayout(IReadOnlyList<NamedOnnxValue> inputs)
    {
        _ports = new Port[inputs.Count];
        for (int i = 0; i < inputs.Count; ++i)
            _ports[i] = Describe(inputs[i]);
    }

    internal bool Matches(IReadOnlyList<NamedOnnxValue> inputs)
    {
        if (inputs.Count != _ports.Length) return false;
        for (int i = 0; i < inputs.Count; ++i)
            if (!_ports[i].Matches(inputs[i])) return false;
        return true;
    }

    internal FixedBufferOnnxValue Pin(int index, NamedOnnxValue input, out long bytes) =>
        _ports[index].Pin(input, out bytes);

    private static Port Describe(NamedOnnxValue input)
    {
        Port Typed<T>(Tensor<T> tensor) where T : unmanaged =>
            new TensorPort<T>(input.Name, tensor.Dimensions.ToArray(), tensor.IsReversedStride);

        return input.Value switch
        {
            Tensor<float> t => Typed(t),
            Tensor<byte> t => Typed(t),
            Tensor<sbyte> t => Typed(t),
            Tensor<ushort> t => Typed(t),
            Tensor<short> t => Typed(t),
            Tensor<int> t => Typed(t),
            Tensor<long> t => Typed(t),
            Tensor<bool> t => Typed(t),
            Tensor<Float16> t => Typed(t),
            Tensor<double> t => Typed(t),
            Tensor<uint> t => Typed(t),
            Tensor<ulong> t => Typed(t),
            Tensor<BFloat16> t => Typed(t),
            _ => throw new NotSupportedException("A fixed-width ONNX tensor is required.")
        };
    }

    private abstract class Port
    {
        internal abstract bool Matches(NamedOnnxValue input);
        internal abstract FixedBufferOnnxValue Pin(NamedOnnxValue input, out long bytes);
    }

    private sealed class TensorPort<T>(string name, int[] dimensions, bool reversed) : Port where T : unmanaged
    {
        internal override bool Matches(NamedOnnxValue input) =>
            input.Name == name && input.Value is Tensor<T> tensor && tensor.IsReversedStride == reversed &&
            tensor.Dimensions.SequenceEqual(dimensions);

        internal override FixedBufferOnnxValue Pin(NamedOnnxValue input, out long bytes)
        {
            var tensor = (Tensor<T>)input.Value;
            bytes = checked(tensor.Length * System.Runtime.CompilerServices.Unsafe.SizeOf<T>());
            return FixedBufferOnnxValue.CreateFromTensor(tensor);
        }
    }
}
