using System.Diagnostics;
using System.IO.Pipes;
using InfiniteGPU.Desktop.Services;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridgeTests;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using InfiniteGPU.Runtime.PyTorch;

using static InfiniteGPU.TestHost.DelegationFixture;
const string Twin = "1b5b2cd5d1f69ca141a446dfb95242cdd8a89dc7eb013668a00735af4f9f020a";
const string Linear = "392511f600c39ac6a1a713c0423e414ca9be7b3b51d70f501c73403686a85bdc";
const string ModelVariable = "INFINITEGPU_TEST_MODEL";
const string CaptureVariable = "INFINITEGPU_TEST_CAPTURE";

if (args is ["--pipe"])
{
    AppContainerToken.RequireCurrent();
    try
    {
        string model = Path.Combine(AppContext.BaseDirectory, "model.py");
        string directory = Environment.GetEnvironmentVariable(CaptureVariable)!;
        switch (Environment.GetEnvironmentVariable(ModelVariable))
        {
            case "TwinHeadFixture": TwinHeadChecks.Run(directory, model, Convert.FromHexString(Twin)); break;
            case "ReviewedFixture": RoutedChecks.Run(directory, model, Convert.FromHexString(Digest)); break;
            case "LinearFixture": LinearChecks.Run(directory, model, Convert.FromHexString(Linear)); break;
            case "ProjectionFixture": ProjectionChecks.Run(directory, model); break;
            case "EmbeddingFixture": EmbeddingChecks.Run(directory, model); break;
            case "PrivateWriteFixture": WriteOracle.Run(directory, model); break;
            case "PrivateOutputFixture": WriteOracle.Run(directory, model, outputs: true); break;
            case "ShapeFixture": ShapeOracle.Run(directory, model); break;
            case "ScalarFixture": ScalarOracle.Run(directory, model); break;
            case "TextFixture": TextOracle.Run(directory, model); break;
            case "PropertyFixture": PropertyOracle.Run(directory, model); break;
            case "TensorStatusFixture": PropertyOracle.Status(directory, model); break;
            case "ScalarProjectionFixture": PropertyOracle.Projections(directory, model); break;
            case "TensorValueFixture": PropertyOracle.Values(directory, model); break;
            case "ContractionFixture": ContractionOracle.Run(directory, model); break;
            case "AttentionFixture": AttentionOracle.Run(directory, model); break;
            case "GridFixture": GridOracle.Run(directory, model); break;
            case "QuantizedLayerFixture": QuantizedLayerOracle.Run(directory,model); break;
            case "ImportedLayerFixture": ImportedLayerOracle.Run(directory,model); break;
            case "LayerPackFixture": LayerPackOracle.Run(directory,model); break;
            case "LayerAdjointFixture": LayerAdjointOracle.Run(directory,model); break;
            case "LayerWrapperFixture": LayerWrapperOracle.Run(directory,model); break;
            case "RecurrentFixture": RecurrentOracle.Run(directory, model); break;
            case "FactoryFixture": FactoryOracle.Run(directory, model); break;
            case "MatrixFixture": MatrixOracle.Run(directory, model); break;
            case "SparseMatrixFixture": SparseMatrixOracle.Run(directory, model); break;
            case "SparseReferenceFixture": SparseMatrixOracle.Run(directory, model, nestedReferencesOnly: true); break;
            case "SparseComponentFixture": SparseMatrixOracle.Run(directory, model, componentsOnly: true); break;
            case "BatchAxisFixture": BatchAxisOracle.Run(directory, model); break;
            case "PaddedFixture": SparseMatrixOracle.Run(directory, model, paddedOnly: true); break;
            case "JaggedOutputFixture": SparseMatrixOracle.Run(directory, model, jaggedDestinationOnly: true); break;
            case "SparseIndicesFixture": MatrixOracle.Run(directory, model, sparseIndicesOnly: true); break;
            case "GroupedMatrixFixture": MatrixOracle.Run(directory, model, groupedOnly: true); break;
            case "LogDetFixture": MatrixOracle.Run(directory, model, logarithmsOnly: true); break;
            case "ComplexFixture": MatrixOracle.Run(directory, model, complexOnly: true); break;
            case "AnyDequantizeFixture": MatrixOracle.Run(directory, model, anyOnly: true); break;
            case "SaturationFixture": SaturationOracle.Run(directory, model); break;
            case "QuantizedAllocationFixture": MatrixOracle.Allocations(directory, model); break;
            case "QuantizedAllocationOutFixture": MatrixOracle.Allocations(directory, model, true); break;
            case "JaggedCacheFixture": PropertyOracle.Axis(directory, model, cached: true); break;
            case "JaggedAxisFixture": PropertyOracle.Axis(directory, model); break;
            case "TensorAssertionFixture": PropertyOracle.Assertions(directory, model); break;
            case "DependencyFixture": PropertyOracle.Dependencies(directory, model); break;
            case "ReverseSliceFixture": ReverseSliceOracle.Run(directory, model); break;
            case "ResetFixture": ResetOracle.Run(directory, model); break;
            case "StorageFixture": StorageOracle.Run(directory, model); break;
            case "CopyFromFixture": CopyFromOracle.Run(directory, model); break;
            case "NibbleProductFixture": NibbleProductOracle.Run(directory, model); break;
            case "StructuredMatrixFixture": StructuredMatrixOracle.Run(directory, model); break;
            case "ScaledMatrixFixture": ScaledMatrixOracle.Run(directory, model); break;
            case "SparseTileFixture": SparseTileOracle.Run(directory, model); break;
            case "PhysicalWeightFixture": PhysicalWeightOracle.Run(directory, model); break;
            case "CompressedFixture": CompressedOracle.Run(directory, model); break;
            case "DynamicWeightFixture": DynamicWeightOracle.Run(directory, model); break;
            case "HalfWeightFixture": HalfWeightOracle.Run(directory, model); break;
            case "WrappedWeightFixture": WrappedWeightOracle.Run(directory, model); break;
            case "ByteWeightFixture": ByteWeightOracle.Run(directory, model); break;
            case "QuantizedCellFixture": QuantizedCellOracle.Run(directory, model); break;
            case "BlockedLayoutFixture": BlockedLayoutOracle.Run(directory, model); break;
            case "BlockedAdjointFixture": BlockedLayoutOracle.Run(directory, model, derivatives: true); break;
            case "DependencyAllocationFixture": DependencyAllocationOracle.Run(directory, model); break;
            case "DenseAllocationFixture": DenseAllocationOracle.Run(directory, model); break;
            case "SparseReductionFixture": SparseReductionOracle.Run(directory, model); break;
            case "QuantizedAtenFixture": MatrixOracle.Run(directory, model, true); break;
            case "ArithmeticBoundaryFixture": ArithmeticOracle.Run(directory, model, ArithmeticOracle.Group.Boundaries); break;
            case "ArithmeticFixture": ArithmeticOracle.Run(directory, model); break;
            case "CoordinateFixture": ArithmeticOracle.Run(directory, model, ArithmeticOracle.Group.Coordinates); break;
            case "PrivateSelectionFixture": ArithmeticOracle.Run(directory, model, ArithmeticOracle.Group.PrivateSelections); break;
            case "EmbeddingWriteFixture": ArithmeticOracle.Run(directory, model, ArithmeticOracle.Group.EmbeddingWrite); break;
            case "SegmentFixture": ArithmeticOracle.Run(directory, model, ArithmeticOracle.Group.Segments); break;
            case "DenseViewFixture": ArithmeticOracle.Run(directory, model, ArithmeticOracle.Group.DenseViews); break;
            case "PathGradientFixture": ArithmeticOracle.Run(directory, model, ArithmeticOracle.Group.QuantilePaths); break;
            case "PrecisionFixture": ArithmeticOracle.Run(directory, model, ArithmeticOracle.Group.Precision); break;
            case "SampleFixture": SampleOracle.Run(directory, model); break;
            case "RandomActivationFixture": SampleOracle.RunActivation(directory, model); break;
            case "SobolFixture": SobolOracle.Run(directory,model); break;
            case "AdaptiveFixture": SampleOracle.Run(directory, model, adaptive: true); break;
            case "SequenceDrawFixture": SampleOracle.Run(directory, model, sequences: true); break;
            case "DistributionFixture": SampleOracle.Run(directory, model, extended: true); break;
            case "InitializerFixture": SampleOracle.Run(directory, model, initialization: true); break;
            case "ShapeWriteFixture": ShapeWriteOracle.Run(directory, model); break;
            case "TensorListFixture": TensorListOracle.Run(directory, model); break;
            case "UnflattenFixture": TensorListOracle.Run(directory, model, unflatten: true); break;
            case "ScanHelperFixture": TupleWriteOracle.Run(directory, model, TupleWriteOracle.Group.ScanHelpers); break;
            case "GridBinsFixture": TupleWriteOracle.Grids(directory, model); break;
            case "ExplicitProductFixture": ExplicitProductOracle.Run(directory, model); break;
            case "HostTransferFixture": HostTransferOracle.Run(directory, model); break;
            case "HostListFixture": TensorListOracle.Run(directory, model, toCpu: true); break;
            case "PrivateMemoryFixture": PrivateMemoryOracle.Run(directory, model); break;
            case "DetachFixture": ShapeWriteOracle.Detach(directory, model); break;
            case "FeatureFixture": FeatureOracle.Run(directory, model); break;
            case "FiniteDifferenceFixture": FiniteDifferenceOracle.Run(directory, model); break;
            case "PartitionFixture": PartitionOracle.Run(directory, model); break;
            case "PartitionGradientFixture": PartitionOracle.Run(directory, model, gradients: true); break;
            case "AttentionWeightFixture": AttentionWeightOracle.Run(directory, model); break;
            case "PackedAttentionFixture": PackedAttentionOracle.Run(directory, model); break;
            case "SelfAttentionFixture": SelfAttentionOracle.Run(directory, model); break;
            case "EncoderFixture": EncoderOracle.Run(directory, model); break;
            case "SequencePaddingFixture": SequencePaddingOracle.Run(directory, model); break;
            case "SequencePaddingGradientFixture": SequencePaddingOracle.Gradients(directory, model); break;
            case "SliceUpdateFixture": SliceUpdateOracle.Run(directory, model); break;
            case "SliceGradientFixture": SliceUpdateOracle.Gradients(directory, model); break;
            case "LayerProjectionFixture": LayerProjectionOracle.Run(directory, model); break;
            case "LayerGradientFixture": LayerProjectionOracle.Gradients(directory, model); break;
            case "GroupProjectionFixture": GroupProjectionOracle.Run(directory, model); break;
            case "GroupGradientFixture": GroupProjectionOracle.Gradients(directory, model); break;
            case "WeightProjectionFixture": WeightProjectionOracle.Run(directory, model); break;
            case "WeightGradientFixture": WeightProjectionOracle.Gradients(directory, model); break;
            case "QuantileFixture": QuantileOracle.Run(directory, model); break;
            case "UnpoolFixture": UnpoolOracle.Run(directory, model); break;
            case "PoolGradientFixture": PoolGradientOracle.Run(directory, model); break;
            case "PoolReplayFixture": PoolGradientOracle.Run(directory, model, replayOnly: true); break;
            case "PoolOutputFixture": CopyOutputOracle.Run(directory, model, pools: true); break;
            case "SlowOutputFixture": TupleWriteOracle.Run(directory, model, TupleWriteOracle.Group.SlowOutput); break;
            case "TupleWriteFixture": TupleWriteOracle.Run(directory, model); break;
            case "ObjectiveFixture": TupleWriteOracle.Run(directory, model, TupleWriteOracle.Group.Objectives); break;
            case "HistogramFixture": TupleWriteOracle.Run(directory, model, TupleWriteOracle.Group.Histograms); break;
            case "MarginFixture": TupleWriteOracle.Run(directory, model, TupleWriteOracle.Group.Margins); break;
            case "FractionFixture": TupleWriteOracle.Run(directory, model, TupleWriteOracle.Group.FractionalPools); break;
            case "SelectionFixture": TupleWriteOracle.Run(directory, model, TupleWriteOracle.Group.Selections); break;
            case "AdjointFixture": TupleWriteOracle.Run(directory, model, TupleWriteOracle.Group.Adjoints); break;
            case "ComponentFixture": TupleWriteOracle.Run(directory, model, TupleWriteOracle.Group.Components); break;
            case "MomentFixture": TupleWriteOracle.Run(directory, model, TupleWriteOracle.Group.Moments); break;
            case "UniqueWriteFixture": TupleWriteOracle.Run(directory, model, TupleWriteOracle.Group.UniqueWrites); break;
            case "PackedRowsFixture": TupleWriteOracle.Run(directory, model, TupleWriteOracle.Group.PackedRows); break;
            case "RunSelectionFixture": TupleWriteOracle.Run(directory, model, TupleWriteOracle.Group.RunSelections); break;
            case "SpatialKernelFixture": TupleWriteOracle.Run(directory, model, TupleWriteOracle.Group.Spatial); break;
            case "SpatialVariantFixture": SpatialVariantOracle.Run(directory, model); break;
            case "BatchWrapperFixture": BatchWrapperOracle.Run(directory, model); break;
            case "ScaleFixture": ScaleOracle.Run(directory, model); break;
            case "OptimizerFixture": OptimizerOracle.Run(directory, model); break;
            case "BatchStageFixture": TupleWriteOracle.Run(directory, model, TupleWriteOracle.Group.Stages); break;
            case "CtcFixture": TupleWriteOracle.Run(directory, model, TupleWriteOracle.Group.Ctc); break;
            case "CellFixture": TupleWriteOracle.Run(directory, model, TupleWriteOracle.Group.Cells); break;
            case "GridGradientFixture": TupleWriteOracle.Run(directory, model, TupleWriteOracle.Group.GridGradients); break;
            case "AttentionResultFixture": AttentionWeightOracle.CompareTraining(directory, model); break;
            case "SizedImageFixture": SizedImageOracle.Run(directory, model); break;
            case "SampleLossFixture": SampleLossOracle.Run(directory, model); break;
            case "SampleLossGradientFixture": SampleLossOracle.Gradients(directory, model); break;
            case "MatrixNormFixture": MatrixNormOracle.Run(directory, model); break;
            case "DenseProductFixture": DenseProductOracle.Run(directory, model); break;
            case "MetricFixture": MetricOracle.Run(directory, model); break;
            case "MetricGradientFixture": MetricOracle.Gradients(directory, model); break;
            case "QuantizationFixture": QuantizationOracle.Run(directory, model); break;
            case "BitFixture": BitOracle.Run(directory, model); break;
            case "MapFixture": MapOracle.Run(directory, model); break;
            case "MapExtensionFixture": MapOracle.Run(directory, model, extensionsOnly: true); break;
            case "SpecialFixture": SpecialFunctionOracle.Run(directory, model); break;
            case "ChannelFixture": ChannelOracle.Run(directory, model); break;
            case "TransposedConvolutionFixture": TransposedConvolutionOracle.Run(directory, model); break;
            case "IndexReductionFixture": IndexReductionOracle.Run(directory, model); break;
            case "StatisticsFixture": StatisticsOracle.Run(directory, model); break;
            case "ReductionOutputFixture": ReductionOutputOracle.Run(directory, model); break;
            case "PolynomialFixture": PolynomialOracle.Run(directory, model); break;
            case "CopyOutputFixture": CopyOutputOracle.Run(directory, model); break;
            case "FilterOutputFixture": CopyOutputOracle.Run(directory, model, filters: true); break;
            case "FilterAdjointFixture": ResizeGradientOracle.Run(directory, model, filters: true); break;
            case "FilterGradientFixture": ResizeGradientOracle.Gradients(directory, model, filters: true); break;
            case "ScatterFixture": ScatterOracle.Run(directory, model); break;
            case "ProductFixture": ProductOracle.Run(directory, model); break;
            case "ReplacementFixture": ReplacementOracle.Run(directory, model); break;
            case "LossFixture": LossOracle.Run(directory, model); break;
            case "LossGradientFixture": LossOracle.Gradients(directory, model); break;
            case "ExtremaFixture": ExtremaOracle.Run(directory, model); break;
            case "TopKFixture": TopKOracle.Run(directory, model); break;
            case "ConversionFixture": ConversionOracle.Run(directory, model); break;
            case "LongRegionFixture": LongRegionOracle.Run(directory, model); break;
            case "EagerFixture": RoutedChecks.RunEager(directory, model, Convert.FromHexString(Digest)); break;
            case "EagerTrainingFixture":
                Directory.SetCurrentDirectory(Path.GetTempPath());
                using (var requests = Console.OpenStandardOutput())
                using (var responses = Console.OpenStandardInput())
                    PyTorchSession.RunDesktop(directory, Convert.FromHexString(Digest),
                        new FxPipeExecutor(requests, responses), default, gradients: true, saveState: true);
                break;
            case "LookupAdjointFixture": GatherGradientOracle.Run(directory, model); break;
            case "InsertionFixture": InsertionOracle.Run(directory, model); break;
            case "MembershipFixture": MembershipOracle.Run(directory, model); break;
            case "LookupGradientFixture": GatherGradientOracle.Gradients(directory, model); break;
            case "AverageAdjointFixture": AverageGradientOracle.Run(directory, model); break;
            case "AverageGradientFixture": AverageGradientOracle.Gradients(directory, model); break;
            case "ResizeAdjointFixture": ResizeGradientOracle.Run(directory, model); break;
            case "ResizeGradientFixture": ResizeGradientOracle.Gradients(directory, model); break;
            case "MaskedFixture": MaskedSoftmaxOracle.Run(directory, model); break;
            case "MaskedGradientFixture": MaskedSoftmaxOracle.Gradients(directory, model); break;
            case "PaddingAdjointFixture": PaddingGradientOracle.Run(directory, model); break;
            case "PaddingGradientFixture": PaddingGradientOracle.Gradients(directory, model); break;
            case "ClassificationFixture": ClassificationOracle.Run(directory, model); break;
            case "ClassificationGradientFixture": ClassificationOracle.Gradients(directory, model); break;
            case "ArrangementFixture": ArrangementOracle.Run(directory, model); break;
            case "ArrangementGradientFixture": ArrangementOracle.Gradients(directory, model); break;
            case "ColumnFixture": ColumnOracle.Run(directory, model); break;
            case "ColumnGradientFixture": ColumnOracle.Gradients(directory, model); break;
            case "WindowFixture": WindowOracle.Run(directory, model); break;
            case "WindowGradientFixture": WindowOracle.Gradients(directory, model); break;
            case "DiagonalFixture": DiagonalOracle.Run(directory, model); break;
            case "DiagonalGradientFixture": DiagonalOracle.Gradients(directory, model); break;
            case "DropoutFixture": DropoutOracle.Run(directory, model); break;
            case "GluFixture": GluOracle.Run(directory, model); break;
            case "ActivationDerivativeFixture": GluOracle.Additional(directory, model); break;
            case "GluGradientFixture": GluOracle.Gradients(directory, model); break;
            case "ActivationFixture": ActivationGradientOracle.Run(directory, model); break;
            case "SoftmaxGradientFixture": SoftmaxGradientOracle.Run(directory, model); break;
            case "ThresholdGradientFixture": ActivationGradientOracle.Threshold(directory, model); break;
            case "IndexFixture": IndexOracle.Run(directory, model); break;
            default: throw new InvalidDataException("Unknown test model.");
        }
        return 0;
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine(ex);
        return 1;
    }
}
if (args is ["--contracts" or "--retry-aten"])
{
    bool retry = args[0] == "--retry-aten";
    if (retry && string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("INFINITEGPU_SIGNATURE_RETRY")))
        throw new ArgumentException("Expected a replay file of explicit ATen signature IDs.");
    var failed = new List<Exception>();
    Action[] checks = [retry ? AtenChecks.Run : ContractChecks.Run, ScalarOracle.Contracts, PropertyOracle.Contracts,
        TextOracle.Contracts, ControlOracle.Contracts, ForwardDualOracle.Contracts, SenderOutputOracle.Contracts,
        TensorFileOracle.Contracts,
        AutogradOracle.Contracts,
        CollectionOracle.Contracts, QueryOracle.Contracts, NamedAxisOracle.Contracts];
    foreach (var check in checks)
    {
        try { check(); }
        catch (Exception error) when (InfiniteGPU.TestHost.SignatureEvidence.MayContinue(error))
        {
            failed.Add(error);
        }
    }
    if (failed.Count != 0) throw new AggregateException("ATen contract checks failed.", failed);
    return 0;
}
if (args is ["--packaged", var image])
{
    string installation = Path.GetFullPath(image);
    string index = Path.Combine(installation, "Capture", "runtime.index");
    var reviewed = ReadFixture("ReviewedFixture", "BRANCH", Digest);
    foreach (bool training in new[] { false, true })
        await DesktopChecks.Run(index, reviewed, Digest, training, installation);
    Console.WriteLine("PASS inference and training with the worker and runtime extracted from the MSI.");
    return 0;
}
if (args is ["--desktop" or "--gradients", var archive])
{
    await DesktopChecks.Run(Path.GetFullPath(archive), ReadFixture("ReviewedFixture", "BRANCH", Digest),
        Digest, gradients: args[0] == "--gradients");
    return 0;
}
if (args is ["--interruptions", var capture])
{
    await DesktopChecks.Interruptions(Path.GetFullPath(capture), ReadFixture("ReviewedFixture", "BRANCH", Digest), Digest);
    return 0;
}
bool projectionOnly = args is ["--projection", _];
bool embeddingOnly = args is ["--embedding", _];
bool writesOnly = args is ["--writes" or "--destinations" or "--probabilities", _];
bool outputsOnly = args is ["--outputs" or "--destinations" or "--probabilities", _];
bool shapesOnly = args is ["--shapes" or "--interpolation", _];
bool scalarsOnly = args is ["--scalars", _];
bool textOnly = args is ["--text", _];
bool arithmeticProfile = args is ["--arithmetic-profile", _];
bool quantizedProfile = arithmeticProfile || args is ["--quantized-profile", _];
bool propertiesOnly = quantizedProfile || args is ["--properties", _];
bool contractionsOnly = args is ["--contractions", _];
bool attentionOnly = args is ["--attention", _];
bool gridOnly = args is ["--grid", _];
bool recurrentOnly = args is ["--recurrent", _];
bool factoryOnly = args is ["--factory", _];
bool matricesOnly = args is ["--matrices", _];
bool sparseOnly = args is ["--sparse-matrices", _];
bool quantizedAtenOnly = quantizedProfile || args is ["--quantized-aten", _];
bool boundary = arithmeticProfile || args is ["--constructor-edges", _];
bool arithmeticOnly = boundary || args is ["--arithmetic", _];
bool derivativeProfile = args is ["--derivative-profile", _];
bool objectiveOnly = derivativeProfile || args is ["--probability-loss", _];
bool numericalProfile = args is ["--numerical-profile", _];
bool histogramsOnly = numericalProfile || args is ["--histograms", _];
bool marginsOnly = numericalProfile || args is ["--margins", _];
bool fractionsOnly = numericalProfile || args is ["--fractional", _];
bool finiteDifferencesOnly = derivativeProfile || args is ["--finite-differences", _];
bool tensorListsOnly = finiteDifferencesOnly || args is ["--tensor-lists", _];
bool partitionOnly = args is ["--partitions", _];
bool quantizationOnly = args is ["--quantization", _];
bool bitsOnly = args is ["--bits", _];
bool mapExtensions = arithmeticProfile || args is ["--map-extensions", _];
bool mapsOnly = mapExtensions || args is ["--maps" or "--destinations" or "--probabilities", _];
bool tupleSpecial = args is ["--tuple-special", _];
bool specialOnly = tupleSpecial || args is ["--special" or "--probabilities", _];
bool channelsOnly = args is ["--channels", _];
bool transposedOnly = args is ["--transposed", _];
bool reductionsOnly = args is ["--index-reductions", _];
bool statisticsOnly = args is ["--statistics", _];
bool reductionOutputsOnly = args is ["--reduction-outputs", _];
bool polynomialsOnly = args is ["--polynomials", _];
bool copiesOnly = args is ["--copy-outputs" or "--destinations" or "--interpolation" or "--glu" or "--diagonal" or "--filtered-resize"
    or "--windows" or "--columns" or "--arrangements" or "--classification" or "--padding-gradients" or "--masked-softmax"
    or "--resize-gradients" or "--pool-gradients" or "--spatial-gradients" or "--lookup-gradients" or "--membership", _];
bool membershipOnly = args is ["--membership", _];
bool layerOnly = args is ["--layer-norm", _];
bool qkvOnly = args is ["--packed-qkv", _];
bool selfAttentionOnly = args is ["--self-attention", _];
bool encoderOnly = args is ["--encoder", _];
bool sequencesOnly = args is ["--pad-sequence", _];
bool slicesOnly = args is ["--slice-updates", _];
bool groupOnly = args is ["--group-norm", _];
bool weightOnly = args is ["--weight-norm", _];
bool tuplesOnly = args is ["--tuple-writes", _];
bool sampleOnly = args is ["--sample-loss", _];
bool metricsOnly = args is ["--metrics", _];
bool lookupOnly = args is ["--lookup-gradients", _];
bool spatial = args is ["--spatial-gradients", _];
bool averageOnly = spatial || args is ["--pool-gradients", _];
bool filtersOnly = derivativeProfile || args is ["--filtered-resize", _];
bool resizeOnly = spatial || filtersOnly || args is ["--resize-gradients", _];
bool maskedOnly = args is ["--masked-softmax", _];
bool paddingOnly = args is ["--padding-gradients", _];
bool classificationOnly = args is ["--classification", _];
bool arrangementOnly = args is ["--arrangements", _];
bool columnsOnly = args is ["--columns", _];
bool windowsOnly = args is ["--windows", _];
bool diagonalOnly = args is ["--diagonal", _];
bool dropoutOnly = args is ["--dropout", _];
bool gluOnly = args is ["--glu", _];
bool scatterOnly = args is ["--scatter", _];
bool productsOnly = args is ["--products", _];
bool replacementsOnly = args is ["--replacements", _];
bool lossOnly = args is ["--loss", _];
bool topKOnly = args is ["--topk" or "--extrema", _];
bool extremaOnly = args is ["--extrema", _];
bool conversionsOnly = args is ["--conversions", _];
bool longRegionOnly = args is ["--long-region", _];
bool eagerOnly = args is ["--eager", _];
bool eagerTraining = args is ["--eager-training", _];
bool activationOnly = args is ["--activations", _];
bool indicesOnly = args is ["--indices", _];
const string selectionPrefix = "--oracles=";
string? selectedFixtures = args is [var first, _] && first.StartsWith(selectionPrefix, StringComparison.Ordinal)
    ? first[selectionPrefix.Length..] : null;
bool oracles = selectedFixtures != null || args is ["--oracles", _];
if (!(sparseOnly || tuplesOnly || sampleOnly || metricsOnly || weightOnly || groupOnly || slicesOnly || encoderOnly || sequencesOnly || selfAttentionOnly || qkvOnly || layerOnly || projectionOnly || embeddingOnly || writesOnly ||
    outputsOnly || scalarsOnly || textOnly || propertiesOnly || shapesOnly || contractionsOnly || bitsOnly || gridOnly || factoryOnly || matricesOnly || quantizedAtenOnly || partitionOnly || recurrentOnly || attentionOnly || quantizationOnly ||
    mapsOnly || specialOnly || tensorListsOnly || arithmeticOnly || objectiveOnly || histogramsOnly || marginsOnly || fractionsOnly ||
    channelsOnly || transposedOnly || reductionsOnly || statisticsOnly || longRegionOnly || conversionsOnly || topKOnly || indicesOnly ||
    reductionOutputsOnly || polynomialsOnly || copiesOnly || scatterOnly || productsOnly || activationOnly || dropoutOnly || diagonalOnly ||
    eagerOnly || eagerTraining || replacementsOnly || lossOnly || oracles || args.Length == 1) ||
    Path.GetFileName(args[^1]) is not ("runtime.index" or "runtime.zip"))
{
    Console.Error.WriteLine("Pass the verified desktop Capture/runtime.index or Capture/runtime.zip.");
    return 2;
}

// Each oracle starts a new interpreter in a fresh AppContainer. Give the
// aggregate run enough time on a single logical processor under build load.
using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(
    oracles ? (selectedFixtures == null ? 150 : 5 + Math.Min(145, 2 * (1 + selectedFixtures.Count(c => c == ',')))) :
    spatial || quantizedProfile || derivativeProfile ? 10 : 6));
using var profile = new WorkerProfile();
using var runtime = new WorkerImage(Path.GetFullPath(args[^1]), profile.Identity, capture: true, ct: deadline.Token);
if (eagerTraining) return await Run("ReviewedFixture", "BRANCH", Digest, 64, "EagerTrainingFixture");
if (projectionOnly) return await Run("ProjectionFixture", "", ProjectionChecks.Digest, 1);
if (embeddingOnly) return await Run("ReviewedFixture", "BRANCH", Digest, 3);
if (sparseOnly)
{
    int projections = await Run("ReviewedFixture", "BRANCH", Digest, SparseMatrixOracle.Count, "SparseMatrixFixture");
    int indices = await Run("ReviewedFixture", "BRANCH", Digest, MatrixOracle.SparseIndexCount, "SparseIndicesFixture");
    return projections | indices;
}
// Share only the verified runtime image. Each oracle still runs in a fresh AppContainer process.
// Every validated selector must run its own fixtures. Only a bare image path
// requests the three model examples below.
if (args.Length == 2)
{
    (bool Selected, string Fixture, int Calls)[] fixtures =
    [
        (false, "SparseMatrixFixture", SparseMatrixOracle.Count),
        (false, "BatchAxisFixture", 1),
        (false, "PaddedFixture", 2),
        (false, "JaggedOutputFixture", 1),
        (false, "SaturationFixture", 1),
        (false, "QuantizedAllocationFixture", 3),
        (false, "QuantizedAllocationOutFixture", 3),
        (false, "JaggedCacheFixture", 1),
        (false, "JaggedAxisFixture", 1),
        (false, "TensorAssertionFixture", 8),
        (false, "DependencyFixture", 7),
        (false, "ReverseSliceFixture", 1),
        (false, "ResetFixture", ResetOracle.Count),
        (false, "StorageFixture", StorageOracle.Count),
        (false, "CopyFromFixture", 4),
        (false, "NibbleProductFixture", NibbleProductOracle.Count),
        (false, "StructuredMatrixFixture", StructuredMatrixOracle.Count),
        (false, "ScaledMatrixFixture", ScaledMatrixOracle.Count),
        (false, "SparseTileFixture", SparseTileOracle.Count),
        (false, "PhysicalWeightFixture", PhysicalWeightOracle.Count),
        (false, "CompressedFixture", CompressedOracle.Count),
        (false, "DynamicWeightFixture", 2),
        (false, "HalfWeightFixture", 4),
        (false, "WrappedWeightFixture", 2),
        (false, "ByteWeightFixture", 4),
        (false, "QuantizedCellFixture", 4),
        (false, "BlockedLayoutFixture", BlockedLayoutOracle.Count),
        (false, "BlockedAdjointFixture", BlockedLayoutOracle.Adjoints),
        (false, "DependencyAllocationFixture", 1),
        (false, "DenseAllocationFixture", DenseAllocationOracle.Count),
        (false, "SparseReductionFixture", 2),
        (reductionsOnly, "IndexReductionFixture", IndexReductionOracle.Count),
        (statisticsOnly, "StatisticsFixture", StatisticsOracle.Count),
        (reductionOutputsOnly || contractionsOnly, "ReductionOutputFixture", ReductionOutputOracle.Count),
        (polynomialsOnly, "PolynomialFixture", PolynomialOracle.Count),
        (copiesOnly || productsOnly || slicesOnly || metricsOnly || contractionsOnly || tuplesOnly || filtersOnly,
            filtersOnly ? "FilterOutputFixture" : "CopyOutputFixture",
            filtersOnly ? CopyOutputOracle.FilterCount : CopyOutputOracle.Count),
        (scatterOnly, "ScatterFixture", ScatterOracle.Count),
        (productsOnly, "ProductFixture", ProductOracle.Count),
        (replacementsOnly, "ReplacementFixture", ReplacementOracle.Count),
        (lossOnly, "LossFixture", LossOracle.Count),
        (lossOnly, "LossGradientFixture", LossOracle.GradientCalls),
        (extremaOnly, "ExtremaFixture", ExtremaOracle.Count),
        (topKOnly, "TopKFixture", TopKOracle.Count),
        (conversionsOnly, "ConversionFixture", ConversionOracle.Count),
        (longRegionOnly, "LongRegionFixture", LongRegionOracle.Count),
        (eagerOnly, "EagerFixture", 10),
        (lookupOnly || tuplesOnly, "LookupAdjointFixture", GatherGradientOracle.Count),
        (membershipOnly, "InsertionFixture", InsertionOracle.Count),
        (membershipOnly, "MembershipFixture", MembershipOracle.Count),
        (lookupOnly, "LookupGradientFixture", GatherGradientOracle.GradientCalls),
        (averageOnly, "AverageAdjointFixture", AverageGradientOracle.Count),
        (averageOnly, "AverageGradientFixture", AverageGradientOracle.GradientCalls),
        (resizeOnly, filtersOnly ? "FilterAdjointFixture" : "ResizeAdjointFixture",
            filtersOnly ? ResizeGradientOracle.FilterCount : ResizeGradientOracle.Count),
        (resizeOnly, filtersOnly ? "FilterGradientFixture" : "ResizeGradientFixture",
            filtersOnly ? ResizeGradientOracle.FilterGradientCalls : ResizeGradientOracle.GradientCalls),
        (maskedOnly, "MaskedFixture", MaskedSoftmaxOracle.Count),
        (maskedOnly, "MaskedGradientFixture", MaskedSoftmaxOracle.GradientCalls),
        (paddingOnly, "PaddingAdjointFixture", PaddingGradientOracle.Count),
        (paddingOnly, "PaddingGradientFixture", PaddingGradientOracle.GradientCalls),
        (classificationOnly, "ClassificationFixture", ClassificationOracle.Count),
        (classificationOnly, "ClassificationGradientFixture", ClassificationOracle.GradientCalls),
        (arrangementOnly, "ArrangementFixture", ArrangementOracle.Count),
        (arrangementOnly, "ArrangementGradientFixture", ArrangementOracle.GradientCalls),
        (columnsOnly, "ColumnFixture", ColumnOracle.Count),
        (columnsOnly, "ColumnGradientFixture", ColumnOracle.GradientCalls),
        (windowsOnly, "WindowFixture", WindowOracle.Count),
        (windowsOnly, "WindowGradientFixture", WindowOracle.GradientCalls),
        (diagonalOnly, "DiagonalFixture", DiagonalOracle.Count),
        (diagonalOnly, "DiagonalGradientFixture", DiagonalOracle.GradientCalls),
        (dropoutOnly, "DropoutFixture", DropoutOracle.Count),
        (gluOnly, "GluFixture", GluOracle.Count),
        (false, "ActivationDerivativeFixture", GluOracle.HigherCalls),
        (gluOnly, "GluGradientFixture", GluOracle.GradientCalls),
        (activationOnly, "ActivationFixture", ActivationGradientOracle.Count),
        (activationOnly, "SoftmaxGradientFixture", SoftmaxGradientOracle.Count),
        (activationOnly, "ThresholdGradientFixture", 2),
        (specialOnly, "SpecialFixture", SpecialFunctionOracle.Count),
        (channelsOnly, "ChannelFixture", ChannelOracle.Count),
        (transposedOnly, "TransposedConvolutionFixture", TransposedConvolutionOracle.Count),
        (indicesOnly, "IndexFixture", IndexOracle.Count),
        (quantizedAtenOnly, "QuantizedAtenFixture", MatrixOracle.QuantizedCount),
        (propertiesOnly, "PropertyFixture", 3),
        (false, "TensorValueFixture", 3),
        (false, "TensorStatusFixture", 3),
        (false, "ScalarProjectionFixture", 6),
        (mapsOnly, mapExtensions ? "MapExtensionFixture" : "MapFixture",
            mapExtensions ? MapOracle.Extensions : MapOracle.Count),
        (writesOnly, "PrivateWriteFixture", WriteOracle.ExpectedCount),
        (outputsOnly, "PrivateOutputFixture", WriteOracle.OutputCalls),
        (contractionsOnly, "ContractionFixture", ContractionOracle.Count),
        (attentionOnly, "AttentionFixture", AttentionOracle.Count),
        (gridOnly, "GridFixture", GridOracle.Count),
        (false, "QuantizedLayerFixture", QuantizedLayerOracle.Calls),
        (false, "ImportedLayerFixture", ImportedLayerOracle.Calls),
        (false, "LayerPackFixture", LayerPackOracle.Calls),
        (false, "LayerAdjointFixture", LayerAdjointOracle.Calls),
        (false, "LayerWrapperFixture", LayerWrapperOracle.Calls),
        (recurrentOnly, "RecurrentFixture", RecurrentOracle.Count),
        (factoryOnly, "FactoryFixture", FactoryOracle.Count),
        (matricesOnly, "MatrixFixture", MatrixOracle.Count),
        (arithmeticOnly, boundary ? "ArithmeticBoundaryFixture" : "ArithmeticFixture",
            boundary ? ArithmeticOracle.BoundaryCount : ArithmeticOracle.Count),
        (false, "CoordinateFixture", ArithmeticOracle.CoordinateCalls),
        (false, "EmbeddingWriteFixture", 1),
        (false, "SegmentFixture", ArithmeticOracle.SegmentCalls),
        (false, "DenseViewFixture", ArithmeticOracle.DenseViewCalls),
        (false, "PathGradientFixture", 4),
        (false, "PrecisionFixture", ArithmeticOracle.PrecisionCalls),
        (false, "SampleFixture", SampleOracle.NativeCalls),
        (false, "RandomActivationFixture", SampleOracle.ActivationCalls),
        (false, "SobolFixture", SobolOracle.Calls),
        (false, "AdaptiveFixture", SampleOracle.AdaptiveCalls),
        (false, "SequenceDrawFixture", SampleOracle.SequenceCalls + 1),
        (false, "DistributionFixture", SampleOracle.DistributionCalls + 1),
        (false, "InitializerFixture", SampleOracle.InitializerCalls),
        (false, "ShapeWriteFixture", ShapeWriteOracle.Count),
        (tensorListsOnly && !finiteDifferencesOnly, "TensorListFixture", TensorListOracle.Count),
        (false, "UnflattenFixture", 1),
        (false, "ScanHelperFixture", TupleWriteOracle.ScanHelpers),
        (false, "GridBinsFixture", TupleWriteOracle.GridCases),
        (false, "ExplicitProductFixture", ExplicitProductOracle.Count),
        (false, "HostTransferFixture", HostTransferOracle.Count),
        (false, "HostListFixture", 1),
        (false, "PrivateMemoryFixture", PrivateMemoryOracle.Calls),
        (false, "PrivateSelectionFixture", ArithmeticOracle.PrivateSelectionCalls),
        (false, "FeatureFixture", FeatureOracle.Calls),
        (finiteDifferencesOnly, "FiniteDifferenceFixture", FiniteDifferenceOracle.Calls),
        (objectiveOnly, "ObjectiveFixture", TupleWriteOracle.ObjectiveCases),
        (histogramsOnly, "HistogramFixture", TupleWriteOracle.HistogramCases),
        (marginsOnly, "MarginFixture", TupleWriteOracle.MarginCases),
        (false, "SelectionFixture", TupleWriteOracle.SelectionCalls),
        (false, "AdjointFixture", TupleWriteOracle.AdjointCases),
        (false, "ComponentFixture", TupleWriteOracle.ComponentCalls),
        (false, "MomentFixture", TupleWriteOracle.MomentCases),
        (false, "UniqueWriteFixture", TupleWriteOracle.UniqueWrites),
        (false, "PackedRowsFixture", TupleWriteOracle.PackedCalls),
        (false, "RunSelectionFixture", TupleWriteOracle.RunSelectionCalls),
        (false, "SpatialKernelFixture", TupleWriteOracle.SpatialCalls),
        (false, "SpatialVariantFixture", SpatialVariantOracle.Calls),
        (false, "BatchWrapperFixture", BatchWrapperOracle.Calls),
        (false, "ScaleFixture", ScaleOracle.Calls),
        (false, "OptimizerFixture", OptimizerOracle.Count),
        (false, "BatchStageFixture", TupleWriteOracle.BatchStageCalls),
        (false, "CtcFixture", TupleWriteOracle.CtcCalls),
        (false, "CellFixture", TupleWriteOracle.CellCalls),
        (false, "GridGradientFixture", TupleWriteOracle.GridAdjointCalls),
        (false, "AttentionResultFixture", AttentionWeightOracle.TrainingCalls),
        (false, "SizedImageFixture", SizedImageOracle.Calls),
        (fractionsOnly, "FractionFixture", TupleWriteOracle.FractionCases),
        (partitionOnly || outputsOnly, "PartitionFixture", PartitionOracle.Count),
        (partitionOnly, "PartitionGradientFixture", PartitionOracle.GradientCalls),
        (attentionOnly, "AttentionWeightFixture", AttentionWeightOracle.Count),
        (qkvOnly || attentionOnly, "PackedAttentionFixture", PackedAttentionOracle.Count),
        (selfAttentionOnly || attentionOnly, "SelfAttentionFixture", SelfAttentionOracle.Count),
        (encoderOnly, "EncoderFixture", EncoderOracle.Count),
        (sequencesOnly, "SequencePaddingFixture", SequencePaddingOracle.Count),
        (sequencesOnly, "SequencePaddingGradientFixture", SequencePaddingOracle.GradientCalls),
        (slicesOnly, "SliceUpdateFixture", SliceUpdateOracle.Count),
        (slicesOnly, "SliceGradientFixture", SliceUpdateOracle.GradientCalls),
        (layerOnly, "LayerProjectionFixture", LayerProjectionOracle.Count),
        (layerOnly, "LayerGradientFixture", LayerProjectionOracle.GradientCalls),
        (groupOnly, "GroupProjectionFixture", GroupProjectionOracle.Count),
        (groupOnly, "GroupGradientFixture", GroupProjectionOracle.GradientCalls),
        (weightOnly, "WeightProjectionFixture", WeightProjectionOracle.Count),
        (weightOnly, "WeightGradientFixture", WeightProjectionOracle.GradientCalls),
        (tuplesOnly, "QuantileFixture", QuantileOracle.Count),
        (tuplesOnly, "UnpoolFixture", UnpoolOracle.Count),
        (tuplesOnly, "PoolGradientFixture", PoolGradientOracle.Count),
        (tuplesOnly || tupleSpecial, "TupleWriteFixture", TupleWriteOracle.TotalCalls),
        (sampleOnly, "SampleLossFixture", SampleLossOracle.Count),
        (sampleOnly, "SampleLossGradientFixture", SampleLossOracle.GradientCalls),
        (contractionsOnly, "DenseProductFixture", DenseProductOracle.Count),
        (contractionsOnly, "MatrixNormFixture", MatrixNormOracle.Count),
        (metricsOnly, "MetricFixture", MetricOracle.Count),
        (metricsOnly, "MetricGradientFixture", MetricOracle.GradientCalls),
        (quantizationOnly, "QuantizationFixture", QuantizationOracle.Count),
        (bitsOnly, "BitFixture", BitOracle.Count),
        (scalarsOnly, "ScalarFixture", 1),
        (textOnly, "TextFixture", 1),
        (shapesOnly, "ShapeFixture", ShapeOracle.Count)
    ];
    // These variants replace the normal fixture in single-family mode. Include
    // both branches when doing a complete pass or replaying a named batch.
    if (oracles)
        fixtures = [.. fixtures,
            (false, "FilterOutputFixture", CopyOutputOracle.FilterCount),
            (false, "FilterAdjointFixture", ResizeGradientOracle.FilterCount),
            (false, "FilterGradientFixture", ResizeGradientOracle.FilterGradientCalls),
            (false, "MapExtensionFixture", MapOracle.Extensions),
            (false, "ArithmeticBoundaryFixture", ArithmeticOracle.BoundaryCount)];
    // MatrixFixture already covers these subsets in a full run.
    if (selectedFixtures != null)
        fixtures = [.. fixtures, (false, "SparseIndicesFixture", MatrixOracle.SparseIndexCount),
            (false, "PoolReplayFixture", PoolGradientOracle.ReplayCount),
            (false, "PoolOutputFixture", CopyOutputOracle.PoolCount),
            (false, "SlowOutputFixture", 1),
            (false, "GroupedMatrixFixture", 1), (false, "SparseReferenceFixture", SparseMatrixOracle.NestedReferenceCount),
            (false, "LogDetFixture", 3),
            (false, "ComplexFixture", 35),
            (false, "AnyDequantizeFixture", 1),
            (false, "DetachFixture", 2),
            (false, "SparseComponentFixture", SparseMatrixOracle.ComponentCount)];
    return await InfiniteGPU.TestHost.NativeBatch.ExecuteAsync(fixtures, oracles, selectedFixtures,
        (fixture, count) => Run("ReviewedFixture", "BRANCH", Digest, count, fixture),
        Console.Error, deadline.Token);
}
int result = await Run("ReviewedFixture", "BRANCH", Digest, 4);
if (result == 0) result = await Run("TwinHeadFixture", "AUTHOR", Twin, 1);
return result == 0 ? await Run("LinearFixture", "CODE", Linear, 1) : result;

async Task<int> Run(string resource, string name, string digest, int count, string? fixture = null)
{
    using var image = new WorkerImage(Environment.ProcessPath!, profile.Identity);
    bool dynamicTraining = fixture == "EagerTrainingFixture";
    var source = resource == "ProjectionFixture" ? ProjectionChecks.Source() : ReadFixture(resource, name, digest);
    if (dynamicTraining)
        Stage(profile.Temporary, source, true, deadline.Token);
    else
        using (var file = new FileStream(Path.Combine(image.DirectoryPath, "model.py"), FileMode.CreateNew))
            file.Write(source);
    var info = new ProcessStartInfo();
    WorkerEnvironment.Configure(info, training: false);
    info.Environment[CaptureVariable] = runtime.DirectoryPath;
    info.Environment[ModelVariable] = fixture ?? (embeddingOnly ? "EmbeddingFixture" : resource);
    info.Environment["USERNAME"] = info.Environment["USER"] = "bridge";
    if (dynamicTraining) info.Environment["TORCH_COMPILE_DISABLE"] = "1";
    info.Environment["OMP_NUM_THREADS"] = info.Environment["MKL_NUM_THREADS"] = "1";
    info.Environment["TORCH_DEVICE_BACKEND_AUTOLOAD"] = "0";
    info.Environment["TORCHINDUCTOR_CACHE_DIR"] = profile.Temporary;
    info.Environment["HOME"] = info.Environment["USERPROFILE"] = profile.Temporary;
    info.Environment["PATH"] = runtime.DirectoryPath + ";" + Environment.SystemDirectory;
    using var input = Channel(PipeDirection.Out);
    using var output = Channel(PipeDirection.In);
    using var error = Channel(PipeDirection.In);
    var (child, job) = SandboxLaunch.Start(profile, image, info.Environment, 4L << 30,
        input, output, error, decoder: false);
    using (child)
    using (job)
    {
        bool gradientPairs = fixture is "LossGradientFixture" or "ThresholdGradientFixture"
            or "GluGradientFixture" or "DiagonalGradientFixture" or "WindowGradientFixture" or "ColumnGradientFixture"
            or "ArrangementGradientFixture" or "ClassificationGradientFixture" or "PaddingGradientFixture"
            or "MaskedGradientFixture" or "ResizeGradientFixture" or "FilterGradientFixture"
            or "AverageGradientFixture" or "LookupGradientFixture"
            or "LayerGradientFixture" or "SequencePaddingGradientFixture" or "SliceGradientFixture" or "GroupGradientFixture"
            or "PartitionGradientFixture"
            or "WeightGradientFixture" or "MetricGradientFixture" or "SampleLossGradientFixture";
        var executor = new ObservedExecutor(new FxRegionExecutor(new RegionRuntime([OrtRegionBackend.Cpu(1)]),
            default, FxBinding.DesktopRegionBytes, training: dynamicTraining || gradientPairs));
        var broker = FxPipeBroker.ServeAsync(output, input, executor, count, deadline.Token);
        var stderr = error.CopyToAsync(Console.OpenStandardError());
        try
        {
            var exit = child.WaitForExitAsync(deadline.Token);
            if (await Task.WhenAny(broker, exit) == broker) await broker;
            await exit;
            await broker;
        }
        finally
        {
            if (!child.HasExited)
            {
                job.Dispose();
                child.WaitForExit(5000);
            }
            input.Dispose();
            output.Dispose();
        }
        await stderr;
        if (child.ExitCode == 0 && dynamicTraining)
        {
            await Inspect(Path.Combine(profile.Temporary, "out"), digest, true, deadline.Token);
            if (executor.BackwardCalls == 0 || executor.Calls - executor.BackwardCalls != 5)
                throw new InvalidDataException("Expected uncompiled forward and backward calls.");
            Console.WriteLine($"PASS fully uncompiled training. Five forward calls and {executor.BackwardCalls} backward calls; verified outputs, loss and both gradients.");
            return 0;
        }
        if (child.ExitCode == 0 && executor.Calls != count)
            throw new InvalidDataException("Unexpected number of completed cross-process FX calls.");
        if (child.ExitCode == 0 && gradientPairs && executor.BackwardCalls * 2 != count)
            throw new InvalidDataException("A differentiable operation skipped its backward region.");
        if (child.ExitCode == 0 && (fixture == "MapFixture" && executor.MappedSteps != 2 * (count - 1) + 4 ||
            fixture == "MapExtensionFixture" && executor.MappedSteps != 2 * count))
            throw new InvalidDataException("Lost a tensor-list origin across the FX pipe.");
        return child.ExitCode;
    }
}

static AnonymousPipeServerStream Channel(PipeDirection direction) =>
    new(direction, HandleInheritability.Inheritable, 65536);


internal sealed class ObservedExecutor(IFxExecutor runtime) : IFxExecutor
{
    internal int Calls { get; private set; }
    internal int MappedSteps { get; private set; }
    internal int BackwardCalls { get; private set; }

    public IReadOnlyList<FxTensor> Execute(FxRegion region, IReadOnlyList<FxTensor> inputs, CancellationToken ct)
    {
        var result = runtime.Execute(region, inputs, ct);
        if (region.ResolvePhase(training: true) == RegionPhase.Backward) ++BackwardCalls;
        MappedSteps += region.Steps.Count(step => step.Call?.MapSource != null);
        ++Calls;
        var trace = region.Steps.Count > 64
            ? $"{region.Steps.Count} operations"
            : string.Join(", ", region.Steps.Select(s => s.Op));
        Console.WriteLine($"Broker call {Calls}, region {region.Id}, CPU completed {trace}.");
        return result;
    }
}
