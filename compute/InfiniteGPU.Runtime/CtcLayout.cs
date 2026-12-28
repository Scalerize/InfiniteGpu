using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal readonly struct CtcLayout
{
    internal int Time { get; }
    internal int Batch { get; }
    internal int Classes { get; }
    internal int Targets { get; }
    internal int States => 2 * Targets + 1;
    internal TensorSpec Output { get; }
    internal long Workspace { get; }
    internal long Work { get; }

    internal CtcLayout(CtcAlignment op, TensorSpec[] inputs)
    {
        int p = op.Gradient ? 1 : 0;
        if (!op.Accepts(inputs.Length) || inputs[p].Type != ScalarType.Float32 ||
            inputs[p].Dimensions is not [var time, var batch, var classes] || op.Blank >= classes ||
            time > 65535 || batch > 4096) throw Invalid();
        long targets;
        if (op.Packed)
        {
            if (inputs[p + 1].Type != ScalarType.Int32 || inputs[p + 1].Dimensions is not [var labels] ||
                labels % batch != 0 || labels / batch > Math.Min(time,256)) throw Invalid();
            targets = labels / batch;
        }
        else
        {
            if (inputs[p + 1].Type != ScalarType.Int64 ||
                inputs[p + 1].Dimensions is not [var rows, var width] || rows != batch) throw Invalid();
            targets = width;
        }
        if (targets > 65535 ||
            batch * time * (2 * targets + 1) > 1L << 24) throw Invalid();
        Time = (int)time;
        Batch = (int)batch;
        Classes = (int)classes;
        Targets = (int)targets;
        if (op.LengthTensors)
        {
            var type = op.Packed ? ScalarType.Int32 : ScalarType.Int64;
            if (!Vector(inputs[p + 2], type) || !Vector(inputs[p + 3], type)) throw Invalid();
        }
        else
        {
            if (op.InputLengths.Length != batch) throw Invalid();
            for (int i = 0; i < batch; ++i) Validate(op, op.InputLengths[i], op.TargetLengths[i], time, targets);
        }
        var alpha = new TensorSpec(ScalarType.Float32, [batch, time, 2 * targets + 1]);
        if (op.Gradient && (!Vector(inputs[0], ScalarType.Float32) || !Vector(inputs[^2], ScalarType.Float32) ||
            inputs[^1].Type != ScalarType.Float32 ||
            !inputs[^1].Dimensions.AsSpan().SequenceEqual(alpha.Dimensions.AsSpan()))) throw Invalid();
        Output = op.Port switch
        {
            CtcPort.LogAlpha => alpha,
            CtcPort.Gradient or CtcPort.PackedGradient => inputs[p],
            _ when op.Reduction == LossReduction.None => new(ScalarType.Float32, [batch]),
            _ => new(ScalarType.Float32, [])
        };
        // One rolling forward/backward row and a small gradient vector tile.
        Workspace = (2 * targets + 1 + (op.Gradient ? Tile : 0)) * sizeof(float);
        Work = batch * time * ((2 * targets + 1) * (op.Gradient ? 34L : 20L) + (op.Gradient ? classes * 8 : 1));
        if (op.Packed)
        {
            Workspace += inputs[0].Bytes + batch * (targets + (op.LengthTensors ? 2 : 0)) * sizeof(long);
            Work += batch * time * classes * 10;
            if (op.Port == CtcPort.PackedGradient)
            {
                Workspace += ((2 * targets + 1) * time + Tile) * sizeof(float);
                Work += batch * time * ((2 * targets + 1) * 34L + classes * 8);
            }
        }

        bool Vector(TensorSpec t, ScalarType type) => t.Type == type && t.Dimensions is [var count] && count == batch;
    }

    internal const int Tile = 256;

    internal static void Validate(CtcAlignment op, long input, long target, long time, long width)
    {
        // PyTorch does not define the inactive tail of the saved alpha tensor.
        // For those ports admit only a dense table with no uninitialized cells.
        if (input < 1 || input > time || target < 0 || target > width ||
            op.Port != CtcPort.Loss && (input != time || target != width)) throw Invalid();
    }

    internal static InvalidDataException Invalid() => new("Invalid CTC time, class, label or saved alignment data.");
}
