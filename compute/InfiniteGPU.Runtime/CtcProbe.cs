using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal static class CtcProbe
{
    internal static TensorRegion Build(CtcPort port, int side)
    {
        int vocab = Math.Max(side, 3);
        var log = new TensorSpec(ScalarType.Float32, [2,1,vocab]);
        var labels = new TensorSpec(ScalarType.Int64, [1,2]);
        var vector = new TensorSpec(ScalarType.Float32, [1]);
        var op = new CtcAlignment(port, 0, port == CtcPort.Loss ? LossReduction.Mean : LossReduction.None,
            false, [2], [2]);
        if (op.Packed) labels = new TensorSpec(ScalarType.Int32, [2]);
        TensorSpec[] inputs = op.Gradient ? [vector, log, labels, vector, new(ScalarType.Float32, [1,2,5])] : [log, labels];
        return new(inputs, [new(op, [.. Enumerable.Range(0, inputs.Length)])], [inputs.Length], 1 << 20);
    }

    // Two distinct labels in two steps have just one complete alignment.
    internal static (byte[][] Inputs, byte[] Expected) Data(CtcPort port, int side, int seed)
    {
        int vocab = Math.Max(side, 3);
        float score = -.25f * (1 + (seed & 3));
        float[] log = [.. Enumerable.Repeat(score, 2 * vocab)];
        byte[] labels = MemoryMarshal.AsBytes(new long[] { 1, 2 }.AsSpan()).ToArray();
        if (port is CtcPort.PackedLoss or CtcPort.PackedGradient)
        {
            labels = MemoryMarshal.AsBytes(new int[] {1,2}.AsSpan()).ToArray();
            if (port == CtcPort.PackedLoss) return ([Bytes(log),labels],Bytes([2 * MathF.Log(vocab)]));
            float[] grad = [.. Enumerable.Repeat(1f / vocab, log.Length)];
            --grad[1];
            --grad[vocab+2];
            return ([Bytes(log),labels],Bytes(grad));
        }
        const float never = float.NegativeInfinity;
        byte[] alpha = Bytes([score,score,never,never,never, 2*score,2*score+MathF.Log(2),2*score,2*score,never]);
        if (port == CtcPort.LogAlpha)
        {
            // The first step has two reachable states. Use zero there to
            // make the next log(2) path independent of FP32 summation order.
            log.AsSpan(0, vocab).Clear();
            return ([Bytes(log), labels], Bytes([0,0,never,never,never, score,score+MathF.Log(2),score,score,never]));
        }
        byte[] loss = Bytes([-2 * score]);
        if (port == CtcPort.Gradient)
        {
            float[] gradient = [.. Enumerable.Repeat(2 * MathF.Exp(score), log.Length)];
            gradient[1] -= 2;
            gradient[vocab + 2] -= 2;
            return ([Bytes([2]), Bytes(log), labels, loss, alpha], Bytes(gradient));
        }
        byte[] expected = port == CtcPort.Loss ? Bytes([-score]) : loss;
        return ([Bytes(log), labels], expected);

        static byte[] Bytes(float[] array) => MemoryMarshal.AsBytes(array.AsSpan()).ToArray();
    }
}
