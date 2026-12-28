using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal static partial class RegionEncoding
{
    private static void RegisterSpecial(Dictionary<Type, Entry> entries)
    {
        Add<ArithmeticRange>(entries, 150,
            static (w, x) =>
            {
                w.Choice(x.Type);
                if (x.Type == ScalarType.Int64)
                {
                    var (start, stop, step) = x.Integers;
                    w.Put(start); w.Put(stop); w.Put(step);
                }
                else
                {
                    var (start, stop, step) = x.Floats;
                    w.Put(start); w.Put(stop); w.Put(step);
                }
            },
            static r => r.Choice<ScalarType>() switch
            {
                ScalarType.Int64 => new(r.Long(), r.Long(), r.Long()),
                ScalarType.Float32 => new(r.Single(), r.Single(), r.Single()),
                _ => throw Invalid()
            });

        Add<DenseFill>(entries, 151,
            static (w, x) =>
            {
                w.Choice(x.Type);
                w.Longs(x.Dimensions);
                if (x.Type == ScalarType.Float32) w.Put(x.Floating);
                else if (x.Type == ScalarType.Int64) w.Put(x.Integer);
                else w.Put(x.Integer != 0);
            },
            static r => r.Choice<ScalarType>() switch
            {
                ScalarType.Float32 => new(r.Longs(), r.Single()),
                ScalarType.Int64 => new(r.Longs(), r.Long()),
                ScalarType.Bool => new(r.Longs(), r.Boolean()),
                _ => throw Invalid()
            });

        Add<GatherAdjoint>(entries, 152,
            static (w, x) =>
            {
                w.Put(x.Embedding);
                if (x.Embedding)
                {
                    w.Put(x.SourceShape[0]); w.Put(x.SourceShape[1]);
                    w.Put(x.PaddingIndex); w.Put(x.ScaleByFrequency);
                }
                else
                {
                    w.Put(x.Kind == OperationKind.GatherElementsGradient);
                    w.Put(x.Axis);
                    if (x.Kind != OperationKind.GatherElementsGradient) w.Longs(x.SourceShape);
                }
            },
            static r => r.Boolean() ? GatherAdjoint.Table(r.Long(), r.Long(), r.Long(), r.Boolean()) :
                r.Boolean() ? GatherAdjoint.Elements(r.Long()) : GatherAdjoint.Select(r.Long(), r.Longs(MaximumRank)));

        Add<SpectralTransform>(entries, 153,
            static (w, x) =>
            {
                bool framed = x.Kind == OperationKind.STFT;
                w.Put(framed); w.Put(framed ? x.Step : x.Axis); w.Maybe(x.Length);
                w.Put(framed ? x.Window : x.Inverse); w.Put(x.OneSided);
            },
            static r => r.Boolean()
                ? SpectralTransform.Framed(r.Int(), r.OptionalInt(), r.Boolean(), r.Boolean())
                : SpectralTransform.Discrete(r.Int(), r.OptionalInt(), r.Boolean(), r.Boolean()));

        Add<Clip>(entries, 154,
            static (w, x) =>
            {
                w.Put(x.Bounds.HasValue);
                if (x.Bounds is { } limits) { w.Put(limits.Item1); w.Put(limits.Item2); }
                else { w.Put(x.Minimum); w.Put(x.Maximum); }
            },
            static r => r.Boolean() ? new Clip(r.Single(), r.Single()) : new Clip(r.Boolean(), r.Boolean()));

        Add<IdentityMatrix>(entries, 155,
            static (w, x) =>
            {
                w.Put(x.Size.HasValue);
                if (x.Size is { } size)
                {
                    w.Put(size.Item1); w.Put(size.Item2); w.Choice(x.Type ?? throw Invalid());
                }
                else { w.Put(x.Offset); w.MaybeType(x.Type); }
            },
            static r => r.Boolean() ? new IdentityMatrix(r.Int(), r.Int(), r.Choice<ScalarType>()) :
                new IdentityMatrix(r.Long(), r.OptionalType()));

        Add<TensorTiling>(entries, 156,
            static (w, x) =>
            {
                bool repeated = x.Kind == OperationKind.RepeatInterleave;
                w.Put(repeated);
                if (repeated) { w.Put(x.Copies[0]); w.Maybe(x.Axis); }
                else w.Longs(x.Copies);
            },
            static r => r.Boolean() ? new TensorTiling(r.Long(), r.OptionalLong()) : new TensorTiling(r.Longs(32)));

        Add<ControlFlow>(entries, 157,
            static (w, x) =>
            {
                w.Choice(x.Kind);
                w.Graph(x.Body, x.Kind == OperationKind.Loop ? 2 : 0);
                switch (x.Kind)
                {
                    case OperationKind.If: w.Graph(x.Alternative ?? throw Invalid()); break;
                    case OperationKind.Loop: w.Put(x.Rounds); w.Put(x.HasCondition); break;
                    case OperationKind.Scan: w.Put(x.Rounds); w.Put(x.Axis); w.Put(x.Reverse); w.Put(x.SingleBatch); break;
                    default: throw Invalid();
                }
            },
            static r => r.Choice<OperationKind>() switch
            {
                OperationKind.If => ControlFlow.Choice(r.Graph(), r.Graph()),
                OperationKind.Loop => ControlFlow.Repeat(r.Graph(2), r.Int(), r.Boolean()),
                OperationKind.Scan => ControlFlow.Fold(r.Graph(), r.Int(), r.Int(), r.Boolean(), r.Boolean()),
                _ => throw Invalid()
            });

        Add<IndexedOperation>(entries, 158,
            static (w, x) =>
            {
                w.Put(x.CoordinateColumns > 0);
                w.Choice(x.Kind);
                if (x.CoordinateColumns > 0) { w.Put(x.CoordinateColumns); w.Choice(x.Reduction); }
                else
                {
                    w.Put(x.BatchDimensions); w.Put(x.Axis); w.Choice(x.Reduction);
                    w.Put(x.AxisVector); w.Put(x.ScalarUpdate); w.Put(x.AllowNegative);
                }
            },
            static r => r.Boolean() ? IndexedOperation.Columns(r.Choice<OperationKind>(), r.Int(), r.Choice<ScatterReduction>()) :
                new IndexedOperation(r.Choice<OperationKind>(), r.Int(), r.Long(), r.Choice<ScatterReduction>(),
                    r.Boolean(), r.Boolean(), r.Boolean()));

        Add<DataSelection>(entries, 159,
            static (w, x) =>
            {
                w.Put(x.View != SelectionView.Standard);
                w.Choice(x.Kind);
                if (x.View == SelectionView.Standard)
                {
                    w.Maybe(x.Axis); w.Put(x.Sorted); w.Put(x.Projection); w.Put(x.CenterBoxes); w.Choice(x.Parameters);
                    return;
                }
                w.Choice(x.View);
                if (x.View == SelectionView.Consecutive) w.Maybe(x.Axis);
                if (x.View is SelectionView.CoordinateColumn or SelectionView.Consecutive) w.Put(x.Projection);
            },
            static r =>
            {
                bool hasView = r.Boolean();
                var kind = r.Choice<OperationKind>();
                if (!hasView) return new DataSelection(kind, r.OptionalInt(), r.Boolean(), r.Int(),
                    r.Boolean(), r.Choice<DetectionInputs>());
                return r.Choice<SelectionView>() switch
                {
                    SelectionView.CoordinateColumn when kind == OperationKind.NonZero => DataSelection.Column(r.Int()),
                    SelectionView.Consecutive when kind == OperationKind.Unique => DataSelection.Runs(r.OptionalInt(), r.Int()),
                    var view => DataSelection.ForView(kind, view)
                };
            });
    }
}
