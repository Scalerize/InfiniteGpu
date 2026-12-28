using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal static partial class RegionEncoding
{
    private static void RegisterStatistics(Dictionary<Type, Entry> entries)
    {
        Add<BatchStatistics>(entries, 10,
            static (w, x) => { w.Put(x.Backward); w.Put(x.Projection); w.Put(x.Epsilon); w.Maybe(x.Momentum); },
            static r => new BatchStatistics(r.Boolean(), r.Int(), r.Single(), r.OptionalFloat()));
        Add<CategoryIndicator>(entries, 13,
            static (w, x) => { w.Put((long)x.Depth); w.Put(x.Axis); w.Choice(x.Policy); },
            static r => new CategoryIndicator(r.Long(), r.Long(), r.Choice<LabelPolicy>()));
        Add<CovarianceMatrix>(entries, 19,
            static (w, x) => { w.Choice(x.Kind); w.Put((long)x.Correction); },
            static r => new CovarianceMatrix(r.Choice<OperationKind>(), r.Long()));
        Add<CumulativeExtremum>(entries, 20,
            static (w, x) => { w.Put(x.Axis); w.Put(x.Minimum); w.Put(x.Indices); },
            static r => new CumulativeExtremum(r.Long(), r.Boolean(), r.Boolean()));
        Add<CumulativeSum>(entries, 22,
            static (w, x) => { w.Put(x.Axis); w.Put(x.Exclusive); w.Put(x.Reverse); w.Put(x.Wide); },
            static r => new CumulativeSum(r.Long(), r.Boolean(), r.Boolean(), r.Boolean()));
        Add<DynamicQuantization>(entries, 25,
            static (w, x) => { w.Choice(x.Output); },
            static r => new DynamicQuantization(r.Choice<QuantizedPort>()));
        Add<ExtremumValue>(entries, 29,
            static (w, x) => { w.Put(x.Minimum); w.Maybe((long?)x.Positions.Axis);
                w.Put(x.Positions.KeepDimensions); w.Put(x.BothValues); },
            static r => new ExtremumValue(r.Boolean(), r.OptionalLong(), r.Boolean(), r.Boolean()));
        Add<FakeQuantization>(entries, 30,
            static (w, x) => { w.Put(x.Scale); w.Put((long)x.ZeroPoint); w.Put((long)x.Minimum);
                w.Put((long)x.Maximum); },
            static r => new FakeQuantization(r.Single(), r.Long(), r.Long(), r.Long()));
        Add<FractionalPooling>(entries, 32,
            static (w, x) => { w.Longs(x.Kernel); w.Longs(x.OutputSize); w.Put(x.Indices); },
            static r => new FractionalPooling(r.Longs(), r.Longs(), r.Boolean()));
        Add<GlobalLpPooling>(entries, 37,
            static (w, x) => { w.Put(x.Order); },
            static r => new GlobalLpPooling(r.Long()));
        Add<LinearQuantization>(entries, 44,
            static (w, x) => { w.Put(x.Quantize); w.Put(x.HasZeroPoint); w.Maybe(x.Axis); w.Choice(x.OutputType); },
            static r => new LinearQuantization(r.Boolean(), r.Boolean(), r.OptionalInt(), r.Choice<ScalarType>()));
        Add<OrderStatistic>(entries, 57,
            static (w, x) => { w.Put(x.Axis); w.Maybe(x.K); w.Put(x.KeepDimensions); w.Put(x.IgnoreNaN);
                w.Put(x.Indices); w.Put(x.Mode); },
            static r => new OrderStatistic(r.Long(), r.OptionalLong(), r.Boolean(), r.Boolean(), r.Boolean(), r.Boolean()));
        Add<QuantizationGradient>(entries, 63,
            static (w, x) => {  },
            static r => new QuantizationGradient());
        Add<RandomSample>(entries, 66,
            static (w, x) => { w.Choice(x.Distribution); w.Choice(x.Type); w.Maybe(x.Seed); w.Put(x.Location);
                w.Put(x.Parameter); w.Put(x.Samples); w.Longs(x.Dimensions); },
            static r => new RandomSample(r.Choice<SampleDistribution>(), r.Choice<ScalarType>(), r.OptionalFloat(),
                r.Single(), r.Single(), r.Int(), r.Longs()));
        Add<RankedSelection>(entries, 67,
            static (w, x) => { w.Put(x.Axis); w.Put(x.Count); w.Put(x.Largest); w.Put(x.Sorted); w.Put(x.NaNsHigh);
                w.Put(x.Indices); },
            static r => new RankedSelection(r.Long(), r.Int(), r.Boolean(), r.Boolean(), r.Boolean(), r.Boolean()));
        Add<Reduction>(entries, 69,
            static (w, x) => { w.Choice(x.Kind); w.Longs(x.Axes); w.Put(x.KeepDimensions); },
            static r => new Reduction(r.Choice<OperationKind>(), r.Longs(), r.Boolean()));
        Add<SortedInsertion>(entries, 87,
            static (w, x) => { w.Put(x.Right); },
            static r => new SortedInsertion(r.Boolean()));
        Add<StatisticalReduction>(entries, 88,
            static (w, x) => { w.Choice(x.Kind); w.Longs(x.Axes); w.Put(x.KeepDimensions); w.Put(x.Correction);
                w.Put(x.Elementwise); w.Put(x.ReturnMean); },
            static r => new StatisticalReduction(r.Choice<OperationKind>(), r.Longs(), r.Boolean(), r.Double(),
                r.Boolean(), r.Boolean()));
        Add<TensorQuantile>(entries, 95,
            static (w, x) => { w.Maybe(x.Axis); w.Put(x.KeepDimensions); w.Put(x.IgnoreNaN); w.Choice(x.Method); },
            static r => new TensorQuantile(r.OptionalLong(), r.Boolean(), r.Boolean(),
                r.Choice<QuantileInterpolation>()));
        Add<TopDetection>(entries, 97,
            static (w, x) => { w.Put(x.CenterBoxes); w.Maybe(x.OverlapThreshold); w.Maybe(x.ScoreThreshold); },
            static r => new TopDetection(r.Boolean(), r.OptionalFloat(), r.OptionalFloat()));
        Add<VectorMetric>(entries, 102,
            static (w, x) => { w.Choice(x.Kind); w.Put(x.Axis); w.Put(x.Epsilon); w.Put(x.KeepDimensions);
                w.Put(x.UseProduct); },
            static r => new VectorMetric(r.Choice<OperationKind>(), r.Long(), r.Single(), r.Boolean(), r.Boolean()));
    }
}
