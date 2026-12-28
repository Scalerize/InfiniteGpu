using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal static class AffineKernel
{
    internal static TensorSpec Shape(AffineSimulation op, TensorSpec[] inputs)
    {
        if (!op.Accepts(inputs.Length) || inputs[0].Type != ScalarType.Float32) throw Invalid();
        int source = op.Backward ? 1 : 0;
        var x = inputs[source];
        if (!inputs[0].Matches(x)) throw Invalid();
        if (op.Scale == null)
        {
            var scale = inputs[source + 1];
            var zero = inputs[source + 2];
            if (scale.Type != ScalarType.Float32 || zero.Type != (op.Learnable ? ScalarType.Float32 : ScalarType.Int32) ||
                !zero.Dimensions.AsSpan().SequenceEqual(scale.Dimensions.AsSpan())) throw Invalid();
            if (op.Axis is int axis)
            {
                if (axis >= x.Dimensions.Length || scale.Dimensions.Length != 1 ||
                    x.Dimensions[axis] != scale.Dimensions[0]) throw Invalid();
            }
            else if (scale.Bytes != sizeof(float) || scale.Dimensions.Length > 1 ||
                op.Learnable && scale.Dimensions.Length != 1) throw Invalid();
            if (op.EnabledInput && (inputs[3].Type != ScalarType.Int32 || inputs[3].Bytes != sizeof(int) ||
                inputs[3].Dimensions.Length > 1)) throw Invalid();
            if (op.Backward && op.Projection != 0) return scale;
        }
        return op.Projection == 0 ? x : new(ScalarType.Bool, x.Dimensions.AsSpan());
    }

    internal static void Run(AffineSimulation op, TensorSpec[] inputs, ReadOnlyMemory<byte>[] data, TensorSpec output,
        Span<byte> result, CancellationToken token)
    {
        if (!Shape(op, inputs).Matches(output)) throw Invalid();
        int source = op.Backward ? 1 : 0;
        var x = MemoryMarshal.Cast<byte, float>(data[source].Span);
        var gradient = op.Backward ? MemoryMarshal.Cast<byte, float>(data[0].Span) : default;
        var values = MemoryMarshal.Cast<byte, float>(result);
        int channels = 1, stride = x.Length;
        if (op.Axis is int axis)
        {
            channels = (int)inputs[source].Dimensions[axis];
            stride = 1;
            for (int d = axis + 1; d < inputs[source].Dimensions.Length; ++d)
                stride *= (int)inputs[source].Dimensions[d];
        }
        bool enabled = !op.EnabledInput || BitConverter.ToInt32(data[3].Span) switch
        {
            0 => false, 1 => true, _ => throw Invalid()
        };
        // One independent sum per channel. No gradient-sized scratch tensors.
        for (int channel = 0; channel < channels; ++channel)
        {
            token.ThrowIfCancellationRequested();
            float scale = op.Scale ?? MemoryMarshal.Cast<byte, float>(data[source + 1].Span)[channel];
            float inverse = 1 / scale;
            if (!(scale > 0) || !float.IsNormal(scale) || !float.IsNormal(inverse)) throw Invalid();
            int zero = op.ZeroPoint;
            if (op.Learnable)
            {
                float learned = MemoryMarshal.Cast<byte, float>(data[source + 2].Span)[channel];
                if (!float.IsFinite(learned)) throw Invalid();
                float rounded = op.Backward && op.Axis == null ? learned + .5f : MathF.Round(learned);
                zero = (int)Math.Clamp(rounded, op.Minimum, op.Maximum);
            }
            else if (op.Scale == null)
                zero = MemoryMarshal.Cast<byte, int>(data[source + 2].Span)[channel];
            if (zero < op.Minimum || zero > op.Maximum) throw Invalid();

            double sum = 0;
            for (int offset = channel * stride; offset < x.Length; offset += stride * channels)
            {
                token.ThrowIfCancellationRequested();
                if (op.Projection == 0 && enabled)
                {
                    AffineLanes.Apply(x.Slice(offset, stride), op.Backward ? gradient.Slice(offset, stride) : default,
                        values.Slice(offset, stride), scale, zero, op.Minimum, op.Maximum, token);
                    continue;
                }
                for (int i = offset; i < offset + stride; ++i)
                {
                    if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                    float entry = x[i];
                    if (!float.IsFinite(entry)) throw Invalid();
                    float q = op.Backward ? MathF.Round(zero + entry * inverse) : MathF.Round(entry * inverse) + zero;
                    bool clipped = q < op.Minimum || q > op.Maximum;
                    if (!op.Backward)
                    {
                        if (op.Projection == 0) values[i] = entry;
                        else result[i] = !enabled || !clipped ? (byte)1 : (byte)0;
                    }
                    else
                    {
                        float value = (Math.Clamp(q, op.Minimum, op.Maximum) - zero) * scale;
                        float derivative = op.Projection == 2 ? (clipped ? -scale : 0) :
                            clipped ? (q < op.Minimum ? op.Minimum : op.Maximum) - zero : (value - entry) * inverse;
                        sum += derivative * gradient[i] * op.GradFactor;
                    }
                }
            }
            if (op.Backward && op.Projection != 0) values[channel] = (float)sum;
        }
    }

    private static InvalidDataException Invalid() => new("Invalid affine quantization shape or parameters.");
}
