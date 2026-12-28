using System.Collections.Immutable;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal static partial class RegionEncoding
{
    private static void RegisterSpatial(Dictionary<Type, Entry> entries)
    {
        Add<ConvolutionCombination>(entries, 142,
            static (w, x) => { w.Operation(x.Window); w.Put(x.SecondOrder); w.Maybe(x.ResidualScale); },
            static r => new ConvolutionCombination(r.Nested<Convolution>() ?? throw Invalid(),
                r.Boolean(), r.OptionalFloat()));
        Add<Convolution>(entries, 120,
            static (w, x) => w.Convolution(x),
            static r => new Convolution(r.Int(), r.Long(), r.Boolean(), r.Longs(3), r.Longs(6), r.Longs(3),
                r.Choice<PaddingMode>(), r.Longs(3)));

        Add<TransposedConvolution>(entries, 121,
            static (w, x) => w.Convolution(x),
            static r => new TransposedConvolution(r.Int(), r.Long(), r.Boolean(), r.Longs(3), r.Longs(6),
                r.Longs(3), r.Longs(3), r.Choice<PaddingMode>(), r.Longs(3), r.Longs(3)));

        Add<LinearResize>(entries, 122,
            static (w, x) =>
            {
                w.Put(x.Rank); w.Longs(x.Parameters); w.Put(x.BySize);
                w.Put(x.Sampling == ResizeSampling.LinearAligned); w.Integers(x.Axes);
            },
            static r => new LinearResize(r.Int(), r.Longs(MaximumRank), r.Boolean(), r.Boolean(), r.Axes()));

        Add<NearestResize>(entries, 123,
            static (w, x) => { w.Put(x.Rank); w.Longs(x.Parameters); w.Put(x.BySize); w.Integers(x.Axes); },
            static r => new NearestResize(r.Int(), r.Longs(MaximumRank), r.Boolean(), r.Axes()));

        Add<FilteredResize>(entries, 124,
            static (w, x) => { w.Choice(x.Sampling); w.Longs(x.Source); w.Longs(x.Parameters); },
            static r => new FilteredResize(r.Choice<ResizeSampling>(), r.Longs(4), r.Longs(2)));

        Add<ImageColumns>(entries, 125,
            static (w, x) =>
            {
                w.Choice(x.Kind);
                w.Longs([x.Rows.Kernel, x.Columns.Kernel]);
                w.Longs([x.Rows.Stride, x.Columns.Stride]);
                w.Longs([x.Rows.Dilation, x.Columns.Dilation]);
                w.Longs([x.Rows.Before, x.Columns.Before, x.Rows.After, x.Columns.After]);
                w.Longs(x.Fold ? [x.Height, x.Width] : []);
            },
            static r => new ImageColumns(r.Choice<OperationKind>(), r.Longs(2), r.Longs(2), r.Longs(2),
                r.Longs(4), r.Longs(2)));

        Add<Pooling>(entries, 126,
            static (w, x) => { w.Choice(x.Kind); w.Pool(x.Axes); w.Put(x.IncludePad); },
            static r => new Pooling(r.Choice<OperationKind>(), r.Longs(3), r.Longs(3), r.Longs(6),
                r.Longs(3), r.Boolean()));

        Add<LpPooling>(entries, 127,
            static (w, x) => { w.Pool(x.Axes); w.Put((long)x.Order); },
            static r => new LpPooling(r.Longs(3), r.Longs(3), r.Longs(6), r.Longs(3), r.Long()));

        Add<RoiPooling>(entries, 128,
            static (w, x) =>
            {
                w.Put(x.Interpolated);
                w.Put(x.Height); w.Put(x.Width); w.Put(x.Scale);
                if (x.Interpolated) { w.Put(x.SamplingRatio); w.Put(x.HalfPixel); w.Put(x.Maximum); }
            },
            static r => r.Boolean()
                ? RoiPooling.Align(r.Int(), r.Int(), r.Single(), r.Int(), r.Boolean(), r.Boolean())
                : RoiPooling.Max(r.Int(), r.Int(), r.Single()));

        Add<IndexedPooling>(entries, 129,
            static (w, x) =>
            {
                w.Operation(x.Windows);
                if (x.Windows == null) w.Longs(x.OutputSize);
                w.Put(x.Indices);
            },
            static r => r.Nested<Pooling>() is { } windows
                ? new IndexedPooling(windows, r.Boolean()) : new IndexedPooling(r.Longs(3), r.Boolean()));

        Add<MaxUnpooling>(entries, 130,
            static (w, x) => { w.Operation(x.Windows); if (x.Windows == null) w.Longs(x.OutputSize); },
            static r => r.Nested<Pooling>() is { } windows
                ? new MaxUnpooling(windows) : new MaxUnpooling(r.Longs(3)));
        Add<TemporalConvolution>(entries, 131,
            static (w, x) => w.Put(x.Window.Axes[0].Before),
            static r => new TemporalConvolution(r.Long()));
        Add<ConvolutionGradient>(entries, 132,
            static (w, x) => { w.Operation(x.Window); w.Put(x.Projection); w.Put(x.Temporal); },
            static r => new ConvolutionGradient(r.Nested<Convolution>() ?? throw Invalid(), r.Int(), r.Boolean()));
        Add<ProductGradient>(entries, 133,
            static (w, x) => { w.Put(x.Linear); w.Put(x.Projection); },
            static r => new ProductGradient(r.Boolean(), r.Int()));
        Add<GridAdjoint>(entries, 134,
            static (w, x) =>
            {
                w.Operation(x.Sampler);
                if (x.Sampler != null) w.Put(x.Coordinates);
                else w.Operation(x.Affine);
            },
            static r => r.Nested<GridSampling>() is { } sampler
                ? new GridAdjoint(sampler, r.Boolean())
                : new GridAdjoint(r.Nested<AffineGrid>() ?? throw Invalid()));
    }

    private sealed partial class Writer
    {
        internal void Convolution(ConvolutionOperation x)
        {
            Put(x.Axes.Length); Put(x.Groups); Put(x.HasBias);
            Longs([.. x.Axes.Select(a => a.Stride)]);
            Longs(x.Padding == PaddingMode.Explicit
                ? [.. x.Axes.Select(a => a.Before), .. x.Axes.Select(a => a.After)] : []);
            Longs([.. x.Axes.Select(a => a.Dilation)]);
            if (x is TransposedConvolution transpose) Longs(transpose.OutputPadding);
            Choice(x.Padding);
            if (x is TransposedConvolution sized) Longs(sized.RequestedShape);
            Longs(x.KernelShape);
        }

        internal void Pool(ImmutableArray<PoolAxis> axes)
        {
            Longs([.. axes.Select(a => a.Kernel)]);
            Longs([.. axes.Select(a => a.Stride)]);
            Longs([.. axes.Select(a => a.Before), .. axes.Select(a => a.After)]);
            Longs([.. axes.Select(a => a.Dilation)]);
        }
    }
}
