using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

internal sealed partial class HybridTextLayout
{
    private sealed record SliceIndex(TransformerShape Shape, TensorStorage? Storage, Costs Resident, Costs Streamed,
        long Buffer, bool Calibrated);
    private SliceIndex? _index;

    // Keep logical element counts separate from the on-disk encoding. A
    // native NVFP4 or MXFP8 matrix stays tiled even for a resident task.
    private sealed class Costs
    {
        private long _shared, _attention, _leader, _queries, _keys, _channels;

        internal void Add(TensorComponent component, long elements)
        {
            checked
            {
                switch (component)
                {
                    case TensorComponent.Shared: _shared += elements; break;
                    case TensorComponent.AttentionShared: _attention += elements; break;
                    case TensorComponent.Leader: _leader += elements; break;
                    case TensorComponent.KeyValueRows: _keys += elements; break;
                    case TensorComponent.FeedForwardRows or TensorComponent.FeedForwardInputs: _channels += elements; break;
                    case var axis when axis.HeadAxis(): _queries += elements; break;
                    default: throw TensorSource.Invalid();
                }
            }
        }

        internal long Elements(TransformerShape model, TensorSlice slice) => checked(_shared +
            (slice.Index == 0 ? _leader : 0) + (slice.Heads == 0 ? 0 : _attention) +
            (long)((Int128)_queries * slice.Heads / model.Heads) + _keys / model.KeyValueHeads * slice.KeyValueHeads +
            _channels / model.Expansion * slice.Neurons);
    }

    internal TensorStorage? SliceStorage(TransformerShape model) => MeasureSlices(model).Storage;

    internal long SliceBytes(TransformerShape model, Workload job, TensorSlice slice)
    {
        var index = MeasureSlices(model);
        checked
        {
            long elements = (job.StreamWeights ? index.Streamed : index.Resident).Elements(model, slice);
            if (slice.Index == 0) elements += _norm.Size.Resident;
            bool tiedPart = model.Tied && slice.Index == 0 && slice.TokenCount > 0;
            if (_feedback != null)
            {
                if (slice.Index == 0) elements += job.StreamWeights ? _feedback.Size.Streamed : _feedback.Size.Resident;
            }
            else if (!job.StreamWeights && (_head.Size.Resident > 0 || tiedPart))
            {
                int rows = slice.TokenCount > 0 ? slice.TokenCount : slice.Index == 0 ? model.Vocabulary : 0;
                elements += (long)model.Width * rows;
            }
            long widest = Math.Max(model.Width, Math.Max((long)slice.Heads * model.HeadWidth, slice.Neurons));
            long batch = job.ChunkTokens * widest;
            if (index.Calibrated && slice.Index == 0 && model.Hybrid?.Feedback?.Codes is { } codes)
            {
                var depth = codes.Depth;
                long depthWidth = Math.Max(Math.Max(depth.Width, depth.Expansion), (long)depth.Heads * depth.HeadWidth);
                batch = Math.Max(batch, depthWidth * codes.Codebooks);
            }
            long calibration = index.Calibrated ? 2L * batch * sizeof(float) : 0;
            return elements * job.WeightBytes + index.Buffer + calibration;
        }
    }

    private SliceIndex MeasureSlices(TransformerShape model)
    {
        var saved = Volatile.Read(ref _index);
        if (saved != null && saved.Shape == model) return saved;
        var tower = model.Hybrid!;
        var tensors = ForStage(new(0, model.Layers), false).Where(t => !t.Auxiliary);
        var physical = TensorStorage.Mixed(model, tensors);
        var resident = new Costs();
        var streamed = new Costs();
        long buffer = _buffer;
        bool calibrated = tower.Storage.Any(c => c >= 'A' + (int)ProjectionStorage.NvFp4WithInput);
        int cursor = 1; // The token lookup precedes the blocks in the encoding table.
        for (int i = 0; i < _layers.Length; ++i)
        {
            string root = tower.Prefix + $"layers.{i}.";
            foreach (var t in WeightLayout.HybridBlock(tower.Geometry, root, i))
            {
                if (tower.Storage[cursor++] >= 'A' + (int)ProjectionStorage.MxFp8) continue;
                var axis = WeightLayout.Component(model, t.Name);
                resident.Add(axis, t.Elements);
                if (t.Dimensions.Length != 2) streamed.Add(axis, t.Elements);
            }
        }
        foreach (var t in tensors)
        {
            if (t.Packing is not { Scaled: true } packing) continue;
            calibrated |= packing.Scales?.Input != null;
            buffer = Math.Max(buffer, ChannelWorkspace.ByteRows(0, packing, t).Streaming);
        }
        var index = new SliceIndex(model, physical, resident, streamed, buffer, calibrated);
        Volatile.Write(ref _index, index);
        return index;
    }
}
