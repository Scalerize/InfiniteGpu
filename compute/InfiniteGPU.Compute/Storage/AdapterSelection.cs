using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Storage;

/// <summary>Map logical FP32 LoRA factors to the worker's interval. The base
/// checkpoint's packing, transposition and rotary permutations do not apply to
/// these factors. They are handled by the projection after applying the adapter.</summary>
internal sealed class AdapterSelection
{
    private readonly TransformerShape _model;
    private readonly TensorSlice _slice;
    private readonly AdapterCheckpoint _target;
    private readonly int _rank;

    internal static AdapterSelection? For(StageDefinition stage, AdapterCheckpoint target) =>
        stage.Layers.Slice is { } slice && !target.Matrices.IsEmpty &&
        !(stage.Workload.Training && slice.Index == 0) ? new(stage, target, slice) : null;

    private AdapterSelection(StageDefinition stage, AdapterCheckpoint target, TensorSlice slice)
    {
        _slice = slice;
        _target = target;
        _rank = stage.Workload.AdapterRank;
        var shape = stage.Config.Shape;
        // Even a tiled GGUF stores its adapter in consecutive logical key groups.
        _model = shape.Delta is { RawParameters: false } delta
            ? shape with { Delta = delta with { RawParameters = true } } : shape;
    }

    internal readonly record struct Factor(int Rows, int Columns, TensorWindow Window)
    {
        internal long Length => checked((long)Rows * Columns * sizeof(float));

        internal IEnumerable<TensorPart> Parts(AdapterCheckpoint.Matrix local, long offset)
        {
            long[] shape = [Rows, Columns];
            var compact = Window.Dimensions(shape);
            if (compact[0] != local.Rows || compact[1] != local.Columns)
                throw new InvalidDataException("Adapter factor dimensions disagree.");
            var (skip, stride, count) = Window.Coordinates(shape, compact, "F32", false);
            long start = checked(offset + skip);
            if (Window.Parts(start, shape, compact, "F32") is { } bands)
            {
                foreach (var band in bands) yield return band;
                yield break;
            }
            count = Math.Max(1L, count);
            long length = local.Length / count;
            for (long i = 0; i < count; ++i) yield return new(checked(start + i * stride), length);
        }
    }

    internal Factor Source(AdapterCheckpoint.Matrix local)
    {
        var (input, output) = AdapterLayout.Layer(_model, local.Layer);
        bool first = local.Name.StartsWith(input.CheckpointPrefix, StringComparison.Ordinal);
        bool a = local.Name.EndsWith(".lora_A.weight", StringComparison.Ordinal);
        var item = first ? input : output;
        int rows = a ? _rank : item.Output, columns = a ? item.Input : _rank;
        if (local.Rows == rows && local.Columns == columns) return new(rows, columns, default);

        bool state = _model.StateSpace != null;
        bool convolution = _model.Hybrid?.Geometry.Operators[local.Layer] == 'c';
        bool recurrent = _model.Delta?.Recurrent(local.Layer) == true;
        var (total, start, count) = state ? (_model.Expansion, _slice.FirstNeuron, _slice.Neurons) :
            (_model.Heads, _slice.FirstHead, _slice.Heads);
        if (!state && !convolution && !recurrent)
        {
            // Q and V adapt their output rows. Multiple ranks can share a KV head.
            if (!first) (total, start, count) = (_model.KeyValueHeads, _slice.FirstKeyValueHead, _slice.KeyValueHeads);
            return new(rows, columns, TensorWindow.Project(rows, total, start, count));
        }
        if (!first)
            return new(rows, columns, TensorWindow.Inputs([rows, columns], total, start, count));
        var component = state ? TensorComponent.StateInput : convolution ? TensorComponent.HybridInput :
            _model.Delta!.JointProjection ? TensorComponent.DeltaJoint : TensorComponent.DeltaQkv;
        var bands = ProjectionBands.For(_model, component);
        return new(rows, columns, bands.Window([rows, columns], total, start, count, false));
    }

    internal IEnumerable<TensorPart> Parts(AdapterCheckpoint.Block source)
    {
        var target = _target.GetBlock(source.Layer);
        long offset = 0, selected = 0;
        for (int i = 0; i < 4; ++i)
        {
            var local = _target.Matrices[target.FirstMatrix + i];
            var factor = Source(local);
            foreach (var part in factor.Parts(local, offset))
            {
                if (part.Start < offset || part.Start > offset + factor.Length - part.Length)
                    throw new InvalidDataException("Invalid adapter factor range.");
                selected = checked(selected + part.Length);
                yield return part;
            }
            offset = checked(offset + factor.Length);
        }
        if (offset != source.Length || selected != target.Length)
            throw new InvalidDataException("Adapter layer sizes disagree.");
    }
}
