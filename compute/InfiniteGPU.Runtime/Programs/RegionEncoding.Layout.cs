using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal static partial class RegionEncoding
{
    private static void RegisterLayout(Dictionary<Type, Entry> entries)
    {
        Add<AffineGrid>(entries, 4,
            static (w, x) => { w.Longs(x.Size); w.Put(x.AlignCorners); },
            static r => new AffineGrid(r.Longs(), r.Boolean()));
        Add<AxisOperation>(entries, 8,
            static (w, x) => { w.Choice(x.Kind); w.Put(x.Axis); },
            static r => new AxisOperation(r.Choice<OperationKind>(), r.Long()));
        Add<AxisRange>(entries, 9,
            static (w, x) => { w.Put(x.Axis); },
            static r => new AxisRange(r.Long()));
        Add<CacheUpdate>(entries, 12,
            static (w, x) => { w.Put(x.Axis); w.Put(x.Positioned); w.Put(x.Circular); },
            static r => new CacheUpdate(r.Int(), r.Boolean(), r.Boolean()));
        Add<ChannelRearrangement>(entries, 15,
            static (w, x) => { w.Choice(x.Kind); w.Put(x.Factor); w.Choice(x.Order); },
            static r => new ChannelRearrangement(r.Choice<OperationKind>(), r.Long(), r.Choice<BlockOrder>()));
        Add<ChunkConcatenation>(entries, 16,
            static (w, x) => { w.Put(x.Axis); w.Put((long)x.Chunks); },
            static r => new ChunkConcatenation(r.Long(), r.Long()));
        Add<GatherOperation>(entries, 34,
            static (w, x) => { w.Choice(x.Kind); w.Put(x.Axis); },
            static r => new GatherOperation(r.Choice<OperationKind>(), r.Long()));
        Add<GridSampling>(entries, 38,
            static (w, x) => { w.Put(x.Rank); w.Choice(x.Interpolation); w.Choice(x.Padding);
                w.Put(x.AlignCorners); w.Put(x.ReflectBeforeRounding); },
            static r => new GridSampling(r.Int(), r.Choice<GridInterpolation>(), r.Choice<GridPadding>(),
                r.Boolean(), r.Boolean()));
        Add<IndexReduction>(entries, 42,
            static (w, x) => { w.Choice(x.Kind); w.Maybe(x.Axis); w.Put(x.KeepDimensions); w.Put(x.SelectLast);
                w.Put(x.PreferNaN); },
            static r => new IndexReduction(r.Choice<OperationKind>(), r.OptionalLong(), r.Boolean(), r.Boolean(),
                r.Boolean()));
        Add<MeshCoordinate>(entries, 53,
            static (w, x) => { w.Longs(x.Shape); w.Put(x.Axis); },
            static r => new MeshCoordinate(r.Longs(), r.Int()));
        Add<PaddingGradient>(entries, 60,
            static (w, x) => { w.Operation(x.Padding); w.Put(x.SpatialRank); },
            static r => new PaddingGradient(r.Nested<TensorPadding>() ?? throw Invalid(), r.Int()));
        Add<QuarterTurn>(entries, 65,
            static (w, x) => { w.Put((long)x.Turns); w.Put(x.First); w.Put(x.Second); },
            static r => new QuarterTurn(r.Long(), r.Long(), r.Long()));
        Add<SampledAxis>(entries, 73,
            static (w, x) => { w.Choice(x.Kind); w.Put((long)x.Steps); w.Put(x.Base); },
            static r => new SampledAxis(r.Choice<OperationKind>(), r.Long(), r.Single()));
        Add<SequenceAssembly>(entries, 76,
            static (w, x) => { w.Choice(x.Kind); },
            static r => new SequenceAssembly(r.Choice<OperationKind>()));
        Add<SequencePadding>(entries, 77,
            static (w, x) => { w.Put(x.BatchFirst); w.Put(x.Left); w.Put(x.Value); },
            static r => new SequencePadding(r.Boolean(), r.Boolean(), r.Double()));
        Add<SequenceReversal>(entries, 78,
            static (w, x) => { w.Put(x.BatchFirst); },
            static r => new SequenceReversal(r.Boolean()));
        Add<ShapeTransform>(entries, 80,
            static (w, x) => { w.Choice(x.Kind); w.Longs(x.Parameters); },
            static r => new ShapeTransform(r.Choice<OperationKind>(), r.Longs()));
        Add<SignalWindow>(entries, 81,
            static (w, x) =>
            {
                w.Choice(x.Kind); w.Put(x.Length); w.Put(x.Periodic);
                w.Put(x.Kind == OperationKind.HammingWindow ? x.Alpha : 0f);
                w.Put(x.Kind is OperationKind.HammingWindow or OperationKind.KaiserWindow ? x.Beta : 0f);
            },
            static r => new SignalWindow(r.Choice<OperationKind>(), r.Int(), r.Boolean(), r.Single(), r.Single()));
        Add<FlatSection>(entries, 136,
            static (w, x) => { w.Put(x.Offset); w.Longs(x.Shape); },
            static r => new FlatSection(r.Long(), r.Longs()));
        Add<CombinationRows>(entries, 137,
            static (w, x) => { w.Put(x.Width); w.Put(x.Replacement); },
            static r => new CombinationRows(r.Int(), r.Boolean()));
        Add<SliceOperation>(entries, 83,
            static (w, x) => { w.Put(x.Rank); w.Longs(x.Starts); w.Longs(x.Ends); w.Longs(x.Axes);
                w.Longs(x.Steps); w.Put(x.RemoveAxis); },
            static r => new SliceOperation(r.Int(), r.Longs(), r.Longs(), r.Longs(), r.Longs(), r.Boolean()));
        Add<SliceRenorm>(entries, 84,
            static (w, x) => { w.Put(x.Axis); w.Put(x.Maximum); },
            static r => new SliceRenorm(r.Long(), r.Single()));
        Add<SliceUpdate>(entries, 85,
            static (w, x) => { w.Operation(x.Selection); w.Longs(x.Dimensions); w.Put(x.ZeroBase); },
            static r => new SliceUpdate(r.Nested<SliceOperation>() ?? throw Invalid(), r.Longs(), r.Boolean()));
        Add<SlidingWindow>(entries, 86,
            static (w, x) => { w.Put(x.Axis); w.Put((long)x.Size); w.Put((long)x.Step); w.Longs(x.OriginalShape); },
            static r => new SlidingWindow(r.Long(), r.Long(), r.Long(), r.Longs()));
        Add<TensorExtent>(entries, 91,
            static (w, x) => { w.Choice(x.Kind); w.Put(x.Start); w.Put(x.End); },
            static r => new TensorExtent(r.Choice<OperationKind>(), r.Long(), r.Long()));
        Add<TensorPadding>(entries, 94,
            static (w, x) => { w.Longs(x.Pads); w.Choice(x.Mode); w.Put(x.Value); },
            static r => new TensorPadding(r.Longs(), r.Choice<BorderMode>(), r.Single()));
        Add<TensorRoll>(entries, 96,
            static (w, x) => { w.Longs(x.Shifts); w.Longs(x.Axes); },
            static r => new TensorRoll(r.Longs(), r.Longs()));
        Add<Transpose>(entries, 99,
            static (w, x) => { w.Longs(x.Permutation); },
            static r => new Transpose(r.Longs()));
    }
}
