using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

/// <summary>Native quantized products admitted through the portable UInt8 subset.</summary>
internal readonly struct QuantizedLayout
{
    internal TensorSpec Output { get; }
    internal long Workspace { get; }
    internal int Terms { get; }

    internal QuantizedLayout(QuantizedProduct product, TensorSpec[] args)
    {
        var input = args[0];
        var weight = args[product.Right];
        if (input.Type != ScalarType.UInt8 || weight.Type != ScalarType.UInt8)
            throw new NotSupportedException("This quantized product needs unsigned 8-bit data and weights.");
        CheckScalar(product.LeftOffset, input.Type);
        CheckScalar(product.RightOffset, weight.Type);
        if (product.Rescale)
        {
            CheckScalar(1, ScalarType.Float32);
            CheckScalar(4, ScalarType.Float32);
            CheckScalar(6, ScalarType.Float32);
            CheckScalar(7, ScalarType.UInt8);
        }

        long[] shape = product.OutputShape(input.Dimensions.AsSpan(), weight.Dimensions.AsSpan());
        Output = new(product.Rescale ? ScalarType.UInt8 : ScalarType.Int32, shape);
        if (product.Window?.HasBias == true &&
            (args[8].Type != ScalarType.Int32 || !args[8].Dimensions.AsSpan().SequenceEqual([shape[1]])))
            throw new InvalidDataException("Expected one integer bias per output channel.");
        Terms = CountTerms(product, input, weight);
        if (Terms > int.MaxValue / (255 * 255))
            throw new NotSupportedException("Integer accumulation could exceed Int32.");
        long elements = Output.Bytes / (product.Rescale ? 1 : sizeof(int));
        // Reserve packed filters, the accumulator and the convolution's lowered input patch matrix.
        Workspace = checked((long)weight.Bytes + elements * sizeof(int) +
            (product.Window == null ? 0 : elements / shape[1] * Terms * product.Window.Groups));

        void CheckScalar(int slot, ScalarType type)
        {
            if (slot < 0) return;
            var spec = args[slot];
            if (spec.Type != type || spec.Dimensions.AsSpan() is not ([] or [1]))
                throw new InvalidDataException("Expected a scalar quantization parameter with its declared type.");
        }
    }

    internal static void ValidateRescale(TensorRegion program, RegionStep step, IRegionInputs inputs,
        CancellationToken cancellation)
    {
        var op = (QuantizedProduct)step.Operation;
        float gain = Scale(1) * Scale(4) / Scale(6);
        if (!float.IsNormal(gain) || !float.IsFinite(gain * int.MaxValue))
            throw new InvalidDataException("Invalid quantization ratio.");
        if (op.Window?.HasBias != true) return;
        int biasSlot = step.Inputs[8];
        if (biasSlot >= inputs.Count || inputs[biasSlot].Length != program.Values[biasSlot].Bytes)
            throw new InvalidDataException("Incorrect quantized bias length.");
        int terms = CountTerms(op, program.Values[step.Inputs[0]], program.Values[step.Inputs[3]]);
        int bound = terms * 255 * 255;
        var bias = MemoryMarshal.Cast<byte, int>(inputs[biasSlot]);
        for (int i = 0; i < bias.Length; i++)
        {
            if ((i & 1023) == 0) cancellation.ThrowIfCancellationRequested();
            if (bias[i] > int.MaxValue - bound || bias[i] < int.MinValue + bound)
                throw new NotSupportedException("Integer bias could overflow the accumulator.");
        }

        float Scale(int port)
        {
            int slot = step.Inputs[port];
            if (slot >= inputs.Count || inputs[slot].Length != sizeof(float))
                throw new InvalidDataException("Expected a single product scale.");
            float scale = BitConverter.ToSingle(inputs[slot]);
            if (scale <= 0 || !float.IsNormal(scale)) throw new InvalidDataException("Invalid product scale.");
            return scale;
        }
    }

    internal static int CountTerms(QuantizedProduct product, TensorSpec input, TensorSpec weight) =>
        checked((int)(product.Window == null ? input.Dimensions[^1] : weight.Bytes / weight.Dimensions[0]));
}
