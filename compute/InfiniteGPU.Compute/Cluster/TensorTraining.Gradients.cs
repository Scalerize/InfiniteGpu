using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Compute.Planning;
using Reduction = InfiniteGPU.Compute.Operators.Exchange;

namespace InfiniteGPU.Compute.Cluster;

public static partial class TensorTraining
{
    /// <summary>A factor is transported in rank-major order. Width includes all packed
    /// bands. Offset is the start of the assigned interval within each dense band.</summary>
    public readonly record struct Factor(int Width, int Offset, Reduction Reduction, int Bands = 1)
    {
        internal void Transfer(Factor full, Span<float> global, Span<float> local, int rows, bool reduce)
        {
            if (Bands < 1 || Bands != full.Bands || Width % Bands != 0 || full.Width % Bands != 0 ||
                Width < 1 || Offset < 0 || Offset > (full.Width - Width) / Bands)
                throw new InvalidDataException("Incompatible tensor gradient intervals.");
            var region = new TensorRegion(checked(rows * Bands), full.Width / Bands, Offset, Width / Bands);
            if (reduce) TensorTiles.Merge(region, global[..region.Storage], local[..region.Elements], Reduction);
            else TensorTiles.Pack(region, global[..region.Storage], local[..region.Elements]);
        }
    }

    /// <summary>Apply the same logical axes to initialization, autograd and the collective.
    /// Two column projections adapt Q and V. A mixer adapts its multi-band input
    /// projection and a row projection whose output is summed across channels.</summary>
    public readonly record struct Factors(Factor FirstA, Factor SecondA, Factor FirstB, Factor SecondB)
    {
        public int Width => checked(FirstA.Width + SecondA.Width + FirstB.Width + SecondB.Width);

        public static Factors For(TransformerShape model, int layer, TensorSlice? slice = null)
        {
            var columns = ProjectionPartition.Linear(ProjectionAxis.Columns);
            var input = new Factor(model.Width, 0, columns.InputGradient);
            int heads = slice?.Heads ?? model.Heads, start = slice?.FirstHead ?? 0;
            bool selective = model.StateSpace != null;
            if (selective || model.Hybrid?.Geometry.Operators[layer] == 'c')
            {
                var rows = ProjectionPartition.Linear(ProjectionAxis.Contracted);
                int bands = selective ? 2 : 3;
                int channels = selective ? slice?.Neurons ?? model.Expansion :
                    checked((int)((long)model.Width * heads / model.Heads));
                int offset = selective ? slice?.FirstNeuron ?? 0 :
                    checked((int)((long)model.Width * start / model.Heads));
                return new(input, new(channels, offset, rows.InputGradient),
                    new(checked(bands * channels), offset, columns.WeightGradient, bands),
                    new(model.Width, 0, rows.OutputExchange));
            }
            int values = slice?.KeyValueHeads ?? model.KeyValueHeads;
            int firstValue = slice?.FirstKeyValueHead ?? 0;
            bool shared = heads < model.Heads / model.KeyValueHeads;
            return new(input, input, new(heads * model.HeadWidth, start * model.HeadWidth, columns.WeightGradient),
                new(values * model.HeadWidth, firstValue * model.HeadWidth, shared ? Reduction.Sum : columns.WeightGradient));
        }
    }

    public readonly record struct Tile(int Layer, int Start, int Rows, Factors Layout)
    {
        public int Elements => checked(Rows * Layout.Width);

        public static Tile At(TransformerShape model, int rank, TensorSlice slice, int index)
        {
            if ((uint)index >= Tiles(model, rank) || !Synchronizes(model, slice))
                throw new InvalidDataException("Invalid tensor gradient tile.");
            int size = TileRows(model);
            int perLayer = 1 + (rank - 1) / size;
            int layer = index / perLayer;
            int start = index % perLayer * size;
            return new(layer, start, Math.Min(size, rank - start),
                Factors.For(model, layer, slice.Index == 0 ? null : slice));
        }

        // Stable wire order is A(first), A(second), B(first)^T, B(second)^T.
        internal void Exchange(Tile full, Span<float> global, Span<float> local, bool reduce)
        {
            if (global.Length != full.Elements || local.Length != Elements || Layer != full.Layer ||
                Start != full.Start || Rows != full.Rows)
                throw new InvalidDataException("Incompatible tensor gradient tiles.");
            var dense = full.Layout;
            Layout.FirstA.Transfer(dense.FirstA, global, local, Rows, reduce);
            global = global[(dense.FirstA.Width * Rows)..];
            local = local[(Layout.FirstA.Width * Rows)..];
            Layout.SecondA.Transfer(dense.SecondA, global, local, Rows, reduce);
            global = global[(dense.SecondA.Width * Rows)..];
            local = local[(Layout.SecondA.Width * Rows)..];
            Layout.FirstB.Transfer(dense.FirstB, global, local, Rows, reduce);
            global = global[(dense.FirstB.Width * Rows)..];
            local = local[(Layout.FirstB.Width * Rows)..];
            Layout.SecondB.Transfer(dense.SecondB, global, local, Rows, reduce);
        }
    }
}
