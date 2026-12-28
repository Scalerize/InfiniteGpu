using System.IO.Pipes;
using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using InfiniteGPU.Runtime.PyTorch;
using InfiniteGPU.TestHost;

namespace InfiniteGPU.PythonBridgeTests;

internal static partial class AtenChecks
{
    internal static void Run()
    {
        var executor = new RegionRuntime([OrtRegionBackend.Cpu(1)]);
        var proof = new SignatureEvidence();
        var signatures = OperationCatalog.Standard.Enumerate().Where(c => c.Id.Domain == "aten").ToArray();
        int bound = 0, privateWrites = 0, explicitOutputs = 0, pureMaps = 0, mappedWrites = 0;
        foreach (var contract in signatures)
        {
            var signature = contract.Schema ?? throw new InvalidDataException("Missing pinned ATen schema.");
            if (!ReferenceEquals(signature, AtenOperations.Resolve(contract.Id.Name, contract.Id.Overload)) ||
                contract.Id.Revision != LibrarySchemas.Standard.TorchVersion)
                throw new InvalidDataException("ATen contract and adapter disagree.");
            if (AtenOperations.Kind(signature) is not { } kind) continue;
            bool mapped = AtenOperations.IsMap(signature);
            int arity = (mapped || AtenOperations.IsPartition(signature) || AtenOperations.IsAffineList(signature)) && signature.WritesState ? 0 :
                signature.Name == "set_data" ? 0 :
                AtenOperations.DenseAttentionArity(signature.Name) is > 0 and var ports ? ports :
                signature.Name == "_sobol_engine_draw" ? 2 :
                signature.Name == "rrelu_with_noise_functional" ? 2 :
                signature.Name is AtenOperations.LayerPack or AtenOperations.LayerState ? 1 :
                kind == OperationKind.RecurrentGradient ? signature.Outputs.Length :
                AtenOperations.IsLayerWrapper(signature.Name) ? signature.Outputs.Length :
                AtenOperations.IsBatchWrapper(signature) ? signature.Outputs.Length :
                signature.Name is "native_batch_norm" or "_native_batch_norm_legit" or "native_batch_norm_backward" ? 3 :
                signature.Name == "_native_batch_norm_legit_functional" ? 5 :
                signature.Name is "_fused_rms_norm" or "_fused_rms_norm_backward" ? 2 :
                signature.Name is "batch_norm_stats" or "batch_norm_update_stats" or "batch_norm_gather_stats" or
                    "batch_norm_gather_stats_with_counts" ? 2 :
                signature.Name == "batch_norm_backward_reduce" ? 4 :
                AtenOperations.IsScaling(signature) ? (signature.WritesState ? AtenOperations.IsScaleList(signature) ? 0 : 1 : 2) :
                kind == OperationKind.OptimizerStep ? (signature.WritesState ? 0 : AtenOperations.OptimizerPorts(signature)) :
                signature.Name is "_ctc_loss" or "_cudnn_ctc_loss" ? 2 :
                kind == OperationKind.CellUpdate ? (signature.Name == "_thnn_fused_gru_cell" ? 2 : 3) :
                kind == OperationKind.CellAdjoint ? (signature.Name == "_thnn_fused_lstm_cell_backward_impl" ? 3 : 5) :
                signature.Name == AttentionWeightOracle.Context ? 2 :
                signature.Name == AttentionWeightOracle.Gradient ? 3 :
                kind == OperationKind.GridSampleGradient ? 2 :
                kind == OperationKind.EmbeddingBag ? 4 :
                kind is OperationKind.ProductGradient or OperationKind.ConvolutionGradient ?
                    (signature.Name is "matmul_backward" or "mkldnn_linear_backward_weights" or
                        "mps_convolution_transpose_backward" ? 2 : 3) :
                kind == OperationKind.Unique ? (signature.Name == "_unique" ? 2 : 3) :
                signature.Name is "_sparse_mm_reduce_impl" or "_sparse_mm_reduce_impl_backward" or "quantized_lstm_cell" ? 2 :
                AtenOperations.IsScanHelper(signature) ? 0 :
                AtenOperations.IsHistogramGrid(signature) ? signature.WritesState ? 0 : signature.Name == "histogramdd" ? 2 : 1 :
                signature.Name is "_pack_sequence" or AtenOperations.WeightQuantization ? 4 :
                AtenOperations.IsPackedSequence(signature) && signature.Name != "_pack_padded_sequence_backward" ? 2 :
                AtenOperations.IsStructuredTile(signature.Name) ? signature.Outputs.Length :
                MatrixOracle.Includes(signature) || MatrixOracle.IncludesQuantized(signature) ||
                    AtenOperations.IsStructuredMatrix(signature.Name)
                    ? MatrixOracle.Arity(signature.Name) :
                RecurrentLayer.Supports(kind) ? (kind == OperationKind.LSTM ? 3 : 2) -
                    (signature.Name.EndsWith("_cell", StringComparison.Ordinal) ? 1 : 0) :
                signature.Name is LayerProjectionOracle.Name or LayerProjectionOracle.Backward or
                    GroupProjectionOracle.Name or GroupProjectionOracle.Backward or PackedAttentionOracle.Name ? 3 :
                signature.Name is "topk" or "sort" or "std_mean" or "var_mean" or "log_sigmoid_forward" or
                    "native_dropout" or AtenOperations.FusedDropout or "_prelu_kernel_backward" or "histogram" or "multilabel_margin_loss_forward" or
                    WeightProjectionOracle.Pair or WeightProjectionOracle.Backward or WeightProjectionOracle.Differentiable or
                    "nll_loss_forward" or "nll_loss2d_forward" or AttentionWeightOracle.Name or SelfAttentionOracle.Name ||
                kind is OperationKind.Extrema or OperationKind.IndexedMaxPool or OperationKind.FractionalPool or OperationKind.CumulativeExtrema or
                    OperationKind.OrderStatistics or OperationKind.Frexp ? 2 : 1;
            proof.Verify(signature, () =>
            {
                if (signature.Outputs.Length != arity || signature.Deprecated)
                    throw new InvalidDataException($"Invalid ATen signature {signature.Name}.{signature.Overload} " +
                        $"(expected {arity} outputs, declared {signature.Outputs.Length}, deprecated={signature.Deprecated}).");
                Exercise(proof.For(signature), signature, kind);
            });
            bound++;
            if (mapped && signature.WritesState) mappedWrites++;
            else if (mapped) pureMaps++;
            else if (signature.Inputs is [.., { Out: true }]) explicitOutputs++;
            else if (signature.WritesState) privateWrites++;
        }
        // Commit per-signature results before unrelated negative checks and totals.
        // A failed guard still fails this executable and must block publication.
        proof.Complete(nameof(AtenChecks));
        // A replay covers only the selected overloads. Check whole-catalog totals
        // and the independent rejection suites in the complete run.
        if (proof.IsRetry)
        {
            Console.WriteLine($"PASS {proof.CasesRun} selected tensor signatures.");
            return;
        }
        // Of the six blocked adjoints, the two functional pool gradients
        // have no destination. Only their .out overloads count as writes.
        int functionalPools = signatures.Count(c => c.Id.Overload.Length == 0 &&
            c.Id.Name is "mkldnn_max_pool2d_backward" or "mkldnn_max_pool3d_backward");
        if (bound != 3045 || privateWrites != 282 || explicitOutputs != 1030 || functionalPools != 2 ||
            privateWrites != BlockedLayoutOracle.PrivateTransposes + OutputResizeOracle.Writes + CounterOracle.Writes + SobolOracle.Writes + ShapeWriteOracle.Count + PrivateMemoryOracle.Writes +
                TupleWriteOracle.ScanHelpers +
                BatchWrapperOracle.Mutations + 2 + // mutable RReLU noise, with and without a private input
                OptimizerOracle.Mutations + ScaleOracle.Mutations +
                SampleOracle.PrivateWrites + ArithmeticOracle.PrivateWrites +
                WriteOracle.ExpectedCount + ScatterOracle.Families + ProductOracle.Writes +
                ReplacementOracle.Writes + DropoutOracle.Writes + BitOracle.ShiftWrites + MatrixNormOracle.InPlace +
                MatrixOracle.ObserverStateWrites + SparseMatrixOracle.Mutations + HalfWeightOracle.PositionalDestinations +
                StorageOracle.Mutations + ResetOracle.Mutations ||
            explicitOutputs != FusedDropoutOracle.Destinations + XorReductionOracle.Outputs + DenseAttentionOracle.Destinations + DiagnosticOracle.Outputs +
                OutputResizeOracle.Destinations + CopyFromOracle.Destinations + StorageOracle.Destinations + ResetOracle.Destinations + ScaledMatrixOracle.Writes +
                HostTransferOracle.Destinations + PrivateMemoryOracle.Outputs + DenseAllocationOracle.Outputs +
                ExplicitProductOracle.Destinations + 1 + // _histogramdd_bin_edges.out
                BatchWrapperOracle.Destinations + 1 + // rrelu_with_noise.out
                OptimizerOracle.Destinations + ScaleOracle.Destinations + SpatialVariantOracle.Destinations +
                FeatureOracle.Outputs + SampleOracle.Outputs + ArithmeticOracle.OutputWrites +
                LayerWrapperOracle.Outputs + LayerAdjointOracle.Outputs + LayerPackOracle.Outputs +
                WriteOracle.OutputCount + TupleWriteOracle.Count +
                ScatterOracle.Families + ProductOracle.Writes +
                SoftmaxGradientOracle.Writes + MatrixNormOracle.Outputs + TupleWriteOracle.ObjectiveWrites + TupleWriteOracle.HistogramWrites +
                TupleWriteOracle.MarginWrites + TupleWriteOracle.FractionWrites + TupleWriteOracle.AdjointWrites +
                TupleWriteOracle.CellsWrites + TupleWriteOracle.CtcWrites + TupleWriteOracle.StageWrites +
                TupleWriteOracle.SpatialWrites +
                TupleWriteOracle.UniqueWrites +
                TupleWriteOracle.ComponentWrites + TupleWriteOracle.GridAdjointWrites + TupleWriteOracle.PackedWrites +
                ReplacementOracle.Writes + LossOracle.Writes + SampleLossOracle.Writes + ActivationGradientOracle.Writes +
                GluOracle.HigherOutputs +
                IndexReductionOracle.OutputSignatures + MatrixOracle.Destinations + MatrixOracle.QuantizedWrites +
                SparseMatrixOracle.Destinations + MatrixOracle.QuantizedAllocationOutputs + BlockedLayoutOracle.Destinations - functionalPools +
                StatisticsOracle.OutputSignatures + ReductionOutputOracle.Count + PolynomialOracle.OutputSignatures +
                CopyOutputOracle.Count + BitOracle.ShiftOutputs + EncoderOracle.PrivateOutputs + PartitionOracle.Writes ||
            bound != AtenOperations.Signatures.Count() || pureMaps != MapOracle.PureCount || mappedWrites != MapOracle.WriteCount)
        {
            var unbound = AtenOperations.Signatures.Where(id => AtenOperations.Resolve(id.Name, id.Overload)
                is not { } schema || AtenOperations.Kind(schema) == null);
            throw new InvalidDataException($"Unexpected ATen signature count {bound}. Unbound {string.Join(", ", unbound)}.");
        }
        NegativeChecks();
        RejectInvalidIndexReductions();
        RejectInvalidStatistics();
        PolynomialOracle.RejectUnsupported();
        ReductionOutputOracle.RejectSparseOnly();
        MetricOracle.RejectProductGradient();
        ArrangementOracle.RejectUnsafe();
        FactoryOracle.RejectInvalidSources();
        MaskedSoftmaxOracle.RejectUnsafe();
        ClassificationOracle.RejectUnsafe();
        CopyOutputOracle.RejectUnsafe();
        ScatterOracle.RejectUnsafe();
        ProductOracle.RejectUnsafe();
        ReplacementOracle.RejectUnsafe();
        LossOracle.RejectUnsafe();
        TupleWriteOracle.RejectUnsafe();
        SoftmaxGradientOracle.RejectUnsafe();
        RejectVisibleWrites();
        BitOracle.CheckWideConstants(executor);
        AttributeChecks(new FxRegionExecutor(executor, default, 4096));
        Pipe(executor).GetAwaiter().GetResult();
        Console.WriteLine($"PASS {proof.CasesRun}/{bound} mapped ATen tensor signatures on CPU (catalog of {signatures.Length}), including {privateWrites} private writes, {explicitOutputs} private out variants, {pureMaps} tensor maps and {mappedWrites} private tensor-list writes, rejected forms and IPC convolution.");
    }

    private static void AttributeChecks(IFxExecutor runtime)
    {
        FxTensor x = Tensor([1, 2, 2, 2], [1, 2, 3, 4, 5, 6, 7, 8]);
        FxTensor w = Tensor([2, 1, 2, 2], [1, 1, 1, 1, 1, 1, 1, 1]);
        Verify(new("conv2d", "padding", [0, 1], new(new AtenInteger("groups", 2), new AtenText("padding", "same"))),
            [x, w], [1, 2, 2, 2], [10, 6, 7, 4, 26, 14, 15, 8]);
        Verify(new("mean", "dim", [0], new(new AtenIntegers("dim", [1, -1]), new AtenFlag("keepdim", true))),
            [x], [1, 1, 2, 1], [3.5f, 5.5f]);
        Verify(new("rsub", "Scalar", [0], new(new AtenNumber("other", 2))),
            [Tensor([2], [1, 4])], [2], [1, -2]);
        Verify(new("hardsigmoid", "", [0], new()),
            [Tensor([2], [-1.5f, 1.5f])], [2], [.25f, .75f]);
        Verify(new("softshrink", "", [0], new(new AtenNumber("lambd", .25))),
            [Tensor([3], [-1, 0, 1])], [3], [-.75f, 0, .75f]);
        Verify(new("linear", "", [0, 1, 2], new()),
            [Tensor([1, 3], [1, 2, 3]), Tensor([2, 3], [1, 0, -1, 3, 1, 0]), Tensor([2], [4, -2])],
            [1, 2], [2, 3]);
        Verify(new("linear", "", [0, 1], new()),
            [Tensor([1, 3], [1, 2, 3]), Tensor([2, 3], [1, 0, -1, 3, 1, 0])],
            [1, 2], [-2, 5]);
        Verify(new("addmm", "", [0, 1, 2], new()),
            [Tensor([2], [4, -2]), Tensor([1, 3], [1, 2, 3]), Tensor([3, 2], [1, 3, 0, 1, -1, 0])],
            [1, 2], [2, 3]);
        Verify(new("hardtanh", "", [0], new(new AtenNumber("min_val", -2), new AtenNumber("max_val", 4))),
            [Tensor([3], [-5, 0, 8])], [3], [-2, 0, 4]);
        Verify(new("avg_pool2d", "", [0], new(new AtenIntegers("kernel_size", [2, 2]))), [x],
            [1, 2, 1, 1], [2.5f, 6.5f]);
        Verify(new("max_pool1d", "", [0], new(new AtenIntegers("kernel_size", [2]),
            new AtenIntegers("stride", [1]), new AtenIntegers("dilation", [2]))),
            [Tensor([1, 1, 5], [2, 1, 0, 3, 6])], [1, 1, 3], [2, 3, 6]);

        static FxTensor Tensor(int[] shape, ReadOnlySpan<float> values) =>
            new(FxElementType.Float32, shape, MemoryMarshal.AsBytes(values).ToArray());

        void Verify(FxAtenCall call, FxTensor[] inputs, int[] shape, ReadOnlySpan<float> expected)
        {
            var region = new FxRegion(0, inputs.Length, [new(FxOp.Aten, 0, Call: call)], [inputs.Length]);
            var result = runtime.Execute(region, inputs, default).Single();
            if (!shape.AsSpan().SequenceEqual(result.Shape) ||
                !MemoryMarshal.Cast<byte, float>(result.Data).SequenceEqual(expected))
                throw new InvalidDataException($"Incorrect ATen attributes for {call.Name}.");
        }
    }

    private static void Exercise(RegionRuntime executor, LibrarySchema schema, OperationKind kind)
    {
        if (PrivateMemoryOracle.Includes(schema))
        {
            PrivateMemoryOracle.Exercise(executor, schema);
            return;
        }
        if (schema.Name == AtenOperations.FusedDropout)
        {
            FusedDropoutOracle.Exercise(executor, schema);
            return;
        }
        if (kind == OperationKind.ReduceXor)
        {
            XorReductionOracle.Exercise(executor, schema);
            return;
        }
        if (DenseAttentionOracle.Includes(schema))
        {
            DenseAttentionOracle.Exercise(executor, schema);
            return;
        }
        if (AtenOperations.IsDiagnostic(schema))
        {
            DiagnosticOracle.Exercise(executor, schema);
            return;
        }
        if (schema.Name is "_add_batch_dim" or "_remove_batch_dim")
        {
            BatchAxisOracle.Exercise(executor, schema);
            return;
        }
        if (AtenOperations.IsHistogramGrid(schema))
        {
            TupleWriteOracle.ExerciseGrid(executor, schema);
            return;
        }
        if (ExplicitProductOracle.Includes(schema))
        {
            ExplicitProductOracle.Exercise(executor, schema);
            return;
        }
        if (AtenOperations.IsStorageReset(schema))
        {
            ResetOracle.Exercise(executor, schema);
            return;
        }
        if (AtenOperations.IsPrivateStorage(schema))
        {
            StorageOracle.Exercise(executor, schema);
            return;
        }
        if (schema.Name is "_resize_output" or "_resize_output_")
        {
            OutputResizeOracle.Exercise(executor, schema);
            return;
        }
        if (schema.Name is "_copy_from" or "_copy_from_and_resize")
        {
            CopyFromOracle.Exercise(executor, schema);
            return;
        }
        if (HostTransferOracle.Includes(schema))
        {
            HostTransferOracle.Exercise(executor, schema);
            return;
        }
        if (AtenOperations.IsBlockedLayout(schema.Name))
        {
            BlockedLayoutOracle.Exercise(executor, schema);
            return;
        }
        if (SpatialVariantOracle.Matches(schema))
        {
            SpatialVariantOracle.Exercise(executor, schema);
            return;
        }
        if (FeatureOracle.Supports(schema))
        {
            FeatureOracle.Exercise(executor, schema);
            return;
        }
        if (AtenOperations.IsDenseAllocation(schema))
        {
            DenseAllocationOracle.Exercise(executor, schema);
            return;
        }
        if (schema.Name == "_make_dep_token")
        {
            DependencyAllocationOracle.Exercise(executor);
            return;
        }
        if (AtenOperations.IsQuantizedAllocation(schema))
        {
            MatrixOracle.ExerciseAllocation(executor, schema);
            return;
        }
        if (schema.Name is "_wrapped_linear_prepack" or "_wrapped_quantized_linear_prepacked")
        {
            WrappedWeightOracle.Exercise(executor, schema);
            return;
        }
        if (schema.Name == AtenOperations.WeightQuantization)
        {
            WeightQuantizationOracle.Exercise(executor);
            return;
        }
        if (AtenOperations.IsByteCell(schema.Name))
        {
            QuantizedCellOracle.Exercise(executor, schema);
            return;
        }
        if (schema.Name == "fbgemm_pack_quantized_matrix" || AtenOperations.IsByteLinear(schema))
        {
            ByteWeightOracle.Exercise(executor, schema);
            return;
        }
        if (schema.Name == "fbgemm_pack_gemm_matrix_fp16" || AtenOperations.IsHalfLinear(schema))
        {
            HalfWeightOracle.Exercise(executor, schema);
            return;
        }
        if (AtenOperations.IsPhysicalWeight(schema.Name))
        {
            PhysicalWeightOracle.Exercise(executor, schema);
            return;
        }
        if (AtenOperations.IsStructuredTile(schema.Name))
        {
            SparseTileOracle.Exercise(executor, schema);
            return;
        }
        if (AtenOperations.IsScaledProduct(schema.Name))
        {
            ScaledMatrixOracle.Exercise(executor, schema);
            return;
        }
        if (AtenOperations.IsStructuredMatrix(schema.Name))
        {
            StructuredMatrixOracle.Exercise(executor, schema);
            return;
        }
        if (schema.Name is "_convert_weight_to_int4pack" or "_weight_int4pack_mm")
        {
            NibbleProductOracle.Exercise(executor, schema);
            return;
        }
        if (schema.Name is "_dyn_quant_pack_4bit_weight" or "_dyn_quant_matmul_4bit")
        {
            DynamicWeightOracle.Exercise(executor, schema);
            return;
        }
        if (schema.Name == "slice_inverse")
        {
            ReverseSliceOracle.Exercise(executor, schema);
            return;
        }
        if (schema.Name == SaturationOracle.Name)
        {
            SaturationOracle.Exercise(executor, schema);
            return;
        }
        if (schema.Name is "_sparse_mm_reduce_impl" or "_sparse_mm_reduce_impl_backward")
        {
            SparseReductionOracle.Exercise(executor, schema);
            return;
        }
        if (SparseMatrixOracle.Includes(schema))
        {
            SparseMatrixOracle.Exercise(executor, schema);
            return;
        }
        if (MatrixOracle.Includes(schema) || MatrixOracle.IncludesQuantized(schema))
        {
            MatrixOracle.Exercise(executor, schema);
            return;
        }
        if (SizedImageOracle.Matches(schema))
        {
            SizedImageOracle.Exercise(executor, schema);
            return;
        }
        if (AtenOperations.IsRandomActivation(schema.Name))
        {
            SampleOracle.ExerciseActivation(executor, schema);
            return;
        }
        if (schema.Name is AtenOperations.LayerPack or AtenOperations.LayerState)
        {
            LayerPackOracle.Exercise(executor,schema);
            return;
        }
        if (kind == OperationKind.RecurrentGradient)
        {
            LayerAdjointOracle.Exercise(executor,schema);
            return;
        }
        if (AtenOperations.IsLayerWrapper(schema.Name))
        {
            LayerWrapperOracle.Exercise(executor,schema);
            return;
        }
        if (AtenOperations.IsBatchWrapper(schema))
        {
            BatchWrapperOracle.Exercise(executor, schema);
            return;
        }
        if (AtenOperations.IsScaling(schema))
        {
            ScaleOracle.Exercise(executor, schema);
            return;
        }
        if (AtenOperations.IsOptimizer(schema))
        {
            OptimizerOracle.Exercise(executor, schema);
            return;
        }
        if (TupleWriteOracle.Separate(schema))
        {
            TupleWriteOracle.Exercise(executor, schema);
            return;
        }
        if (AtenOperations.IsShapeWrite(schema))
        {
            ShapeWriteOracle.Exercise(executor, schema);
            return;
        }
        if (AtenOperations.IsSample(schema) || AtenOperations.IsInitializer(schema))
        {
            SampleOracle.Exercise(executor, schema);
            return;
        }
        if (kind == OperationKind.CounterRandom)
        {
            CounterOracle.Exercise(executor, schema);
            return;
        }
        if (kind == OperationKind.SobolSequence)
        {
            SobolOracle.Exercise(executor,schema);
            return;
        }
        if (ArithmeticOracle.Includes(schema))
        {
            ArithmeticOracle.Exercise(executor, schema);
            return;
        }
        if (schema.Inputs.Length == 0)
        {
            FactoryOracle.Exercise(executor, schema);
            return;
        }
        if (AtenOperations.IsGradientList(schema))
        {
            FiniteDifferenceOracle.Exercise(executor, schema);
            return;
        }
        if (AtenOperations.IsListView(schema))
        {
            TensorListOracle.Exercise(executor, schema);
            return;
        }
        if (AtenOperations.IsPartition(schema))
        {
            PartitionOracle.Exercise(executor, schema);
            return;
        }
        if (schema.Name is "native_batch_norm" or "_native_batch_norm_legit" or "native_batch_norm_backward" ||
            TupleWriteOracle.IsMoment(schema) || TupleWriteOracle.IsGridAdjoint(schema) ||
            TupleWriteOracle.IsRunSelection(schema))
        {
            TupleWriteOracle.Exercise(executor, schema);
            return;
        }
        if (schema.WritesState && schema.Outputs.Length > 1 ||
            kind is OperationKind.IndexedMaxPool or OperationKind.CumulativeExtrema or
                OperationKind.OrderStatistics or OperationKind.EmbeddingBag)
        {
            TupleWriteOracle.Exercise(executor, schema);
            return;
        }
        if (AtenOperations.IsTensorListLayer(schema))
        {
            ImportedLayerOracle.Exercise(executor,schema);
            return;
        }
        if (RecurrentLayer.Supports(kind))
        {
            RecurrentOracle.Exercise(executor, schema);
            return;
        }
        if (kind == OperationKind.BitShift)
        {
            BitOracle.Exercise(executor, schema);
            return;
        }
        if (kind == OperationKind.SearchSorted && !schema.WritesState)
        {
            InsertionOracle.Exercise(executor, schema);
            return;
        }
        if (kind == OperationKind.IsIn && !schema.WritesState)
        {
            MembershipOracle.Exercise(executor, schema);
            return;
        }
        if (kind is OperationKind.SliceGradient or OperationKind.SliceScatter && !schema.WritesState)
        {
            SliceUpdateOracle.Exercise(executor, schema);
            return;
        }
        if (schema.Name == SequencePaddingOracle.Name)
        {
            SequencePaddingOracle.Exercise(executor, schema);
            return;
        }
        if (schema.Name == EncoderOracle.Name)
        {
            EncoderOracle.Exercise(executor, schema);
            return;
        }
        if (schema.Name == SelfAttentionOracle.Name)
        {
            SelfAttentionOracle.Exercise(executor, schema);
            return;
        }
        if (schema.Name == PackedAttentionOracle.Name)
        {
            PackedAttentionOracle.Exercise(executor, schema);
            return;
        }
        if (SampleLoss.Supports(kind))
        {
            SampleLossOracle.Exercise(executor, schema);
            return;
        }
        if (MatrixNormOracle.Matches(schema))
        {
            MatrixNormOracle.Exercise(executor, schema);
            return;
        }
        if (!schema.WritesState && (DenseContraction.Supports(kind) || schema.Name is "tensordot" or "_addmm_activation"))
        {
            DenseProductOracle.Exercise(executor, schema);
            return;
        }
        if (VectorMetric.Supports(kind) && !schema.WritesState)
        {
            MetricOracle.Exercise(executor, schema);
            return;
        }
        if (kind is OperationKind.WeightNormalization or OperationKind.WeightNormalizationGradient ||
            schema.Name == WeightProjectionOracle.Length)
        {
            WeightProjectionOracle.Exercise(executor, schema);
            return;
        }
        if (schema.Name is GroupProjectionOracle.Name or GroupProjectionOracle.Backward)
        {
            GroupProjectionOracle.Exercise(executor, schema);
            return;
        }
        if (schema.Name is LayerProjectionOracle.Name or LayerProjectionOracle.Backward)
        {
            LayerProjectionOracle.Exercise(executor, schema);
            return;
        }
        if (schema.Name is AttentionWeightOracle.Context or AttentionWeightOracle.Gradient)
        {
            AttentionWeightOracle.ExerciseTraining(executor, schema);
            return;
        }
        if (schema.Name == AttentionWeightOracle.Name)
        {
            AttentionWeightOracle.Exercise(executor, schema);
            return;
        }
        if (kind is OperationKind.GatherGradient or OperationKind.GatherElementsGradient or
            OperationKind.EmbeddingBagGradient && !schema.WritesState)
        {
            GatherGradientOracle.Exercise(executor, schema);
            return;
        }
        if (kind == OperationKind.Quantile && !schema.WritesState)
        {
            QuantileOracle.Exercise(executor, schema);
            return;
        }
        if (kind == OperationKind.MaxUnpool && !schema.WritesState)
        {
            UnpoolOracle.Exercise(executor, schema);
            return;
        }
        if (kind == OperationKind.IndexedMaxPoolGradient && !schema.WritesState)
        {
            PoolGradientOracle.Exercise(executor, schema);
            return;
        }
        if (kind == OperationKind.AveragePoolGradient && !schema.WritesState)
        {
            AverageGradientOracle.Exercise(executor, schema);
            return;
        }
        if (!schema.WritesState && (kind == OperationKind.ResizeGradient ||
            kind == OperationKind.Resize && ResizeGradientOracle.Filtered(schema)))
        {
            ResizeGradientOracle.Exercise(executor, schema);
            return;
        }
        if (MaskedNormalization.Supports(kind) && !schema.WritesState)
        {
            MaskedSoftmaxOracle.Exercise(executor, schema);
            return;
        }
        if (kind == OperationKind.PaddingGradient && !schema.WritesState)
        {
            PaddingGradientOracle.Exercise(executor, schema);
            return;
        }
        if (ClassificationOracle.Includes(schema))
        {
            ClassificationOracle.Exercise(executor, schema);
            return;
        }
        if (ArrangementOracle.Includes(schema))
        {
            ArrangementOracle.Exercise(executor, schema);
            return;
        }
        if (ColumnOracle.Includes(schema))
        {
            ColumnOracle.Exercise(executor, schema);
            return;
        }
        if (WindowOracle.Includes(schema))
        {
            WindowOracle.Exercise(executor, schema);
            return;
        }
        if (DiagonalOracle.Includes(schema))
        {
            DiagonalOracle.Exercise(executor, schema);
            return;
        }
        if (kind == OperationKind.InactiveDropout)
        {
            DropoutOracle.Exercise(executor, schema);
            return;
        }
        if (kind == OperationKind.Extrema)
        {
            ExtremaOracle.Exercise(executor, schema);
            return;
        }
        if (GluOracle.Includes(schema) || GluOracle.IncludesAdditional(schema))
        {
            GluOracle.Exercise(executor, schema);
            return;
        }
        if (SoftmaxGradientOracle.Includes(schema))
        {
            SoftmaxGradientOracle.Exercise(executor, schema);
            return;
        }
        if (LossOracle.Includes(schema))
        {
            LossOracle.Exercise(executor, schema);
            return;
        }
        if (ReplacementOracle.Includes(schema))
        {
            ReplacementOracle.Exercise(executor, schema);
            return;
        }
        if (ProductOracle.Includes(schema))
        {
            ProductOracle.Exercise(executor, schema);
            return;
        }
        if (kind == OperationKind.ScatterElements)
        {
            ScatterOracle.Exercise(executor, schema);
            return;
        }
        if (kind is >= OperationKind.ThresholdGradient and <= OperationKind.TanhGeluGradient)
        {
            ActivationGradientOracle.Exercise(executor, schema);
            return;
        }
        if (kind is OperationKind.Cast or OperationKind.CastLike && !schema.WritesState)
        {
            ExerciseConversion(executor, schema, kind);
            return;
        }
        if (kind == OperationKind.TopK && !schema.WritesState)
        {
            ExerciseSelection(executor, schema);
            return;
        }
        if (AtenOperations.NeedsDedicatedOutput(schema))
        {
            CopyOutputOracle.Exercise(executor, schema);
            return;
        }
        if (FactoryOracle.Matches(schema.Name))
        {
            FactoryOracle.Exercise(executor, schema);
            return;
        }
        if (kind is OperationKind.GridSample or OperationKind.AffineGrid)
        {
            GridOracle.Exercise(executor, schema);
            return;
        }
        if (kind == OperationKind.OrthogonalPolynomial)
        {
            PolynomialOracle.Exercise(executor, schema);
            return;
        }
        if (ReductionOutputOracle.Matches(schema))
        {
            ReductionOutputOracle.Exercise(executor, schema);
            return;
        }
        if (StatisticsOracle.Matches(kind))
        {
            ExerciseStatistics(executor, schema, kind);
            return;
        }
        if (kind is OperationKind.ArgMax or OperationKind.ArgMin)
        {
            ExerciseIndexReduction(executor, schema);
            return;
        }
        if (kind is OperationKind.GroupNormalization or OperationKind.InstanceNormalization)
        {
            AtenArguments arguments = kind == OperationKind.GroupNormalization
                ? new(new AtenInteger("num_groups", 2))
                : new(new AtenFlag("use_input_stats", true), new AtenNumber("momentum", .1),
                    new AtenNumber("eps", 1e-5), new AtenFlag("cudnn_enabled", false));
            var call = new FxAtenCall(schema.Name, schema.Overload, [0, 1, 2], arguments);
            static byte[] Bytes(params ReadOnlySpan<float> numbers) => MemoryMarshal.AsBytes(numbers).ToArray();
            FxTensor[] samples =
            [
                new(FxElementType.Float32, [1, 2, 2], Bytes(1, 3, 5, 3)),
                new(FxElementType.Float32, [2], Bytes(1, 2)),
                new(FxElementType.Float32, [2], Bytes(.25f, -.25f))
            ];
            var graph = new FxRegion(0, 3, [new(FxOp.Aten, 0, Call: call)], [3]);
            var actual = new FxRegionExecutor(executor, default, 4096).Execute(graph, samples, default).Single();
            ReadOnlySpan<float> measured = MemoryMarshal.Cast<byte, float>(actual.Data);
            ReadOnlySpan<float> expected = [-.75f, 1.25f, 1.75f, -2.25f];
            if (!actual.Shape.SequenceEqual(samples[0].Shape) || measured.Length != expected.Length)
                throw new InvalidDataException("Channel normalization mismatch.");
            for (int i = 0; i < measured.Length; i++)
                if (!(Math.Abs(measured[i] - expected[i]) < 2e-5f))
                    throw new InvalidDataException("Incorrect channel normalization value.");
            return;
        }
        if (AtenOperations.IsMap(schema))
        {
            ExerciseMap(executor, schema, kind);
            return;
        }
        int spatial = schema.Name switch
        {
            "conv1d" or "conv_transpose1d" => 1,
            "conv_transpose3d" or "slow_conv_transpose3d" => 3,
            "conv3d" or "slow_conv3d" or "slow_conv3d_forward" or "slow_conv_dilated3d" or "conv_depthwise3d" => 3,
            _ => 2
        };
        int rank = kind switch
        {
            OperationKind.Conv or OperationKind.ConvTranspose => spatial + 2,
            OperationKind.GlobalAveragePool or OperationKind.GlobalMaxPool or OperationKind.AveragePool or
                OperationKind.MaxPool => schema.Name[^2] - '0' + 2,
            OperationKind.Concat => 3,
            OperationKind.Attention => 4,
            OperationKind.DepthToSpace or OperationKind.SpaceToDepth or OperationKind.ChannelShuffle => 4,
            OperationKind.Pad when schema.Name.StartsWith("reflection_pad", StringComparison.Ordinal) ||
                schema.Name.StartsWith("replication_pad", StringComparison.Ordinal) => schema.Name[^2] - '0' + 2,
            OperationKind.Pad => 3,
            OperationKind.Resize => schema.Name[^2] - '0' + 2,
            OperationKind.MatMul when schema.Name == "bmm" => 3,
            OperationKind.MatMul when schema.Name is "dot" or "inner" or "vdot" or "linalg_vecdot" => 1,
            OperationKind.RepeatInterleave => 1,
            _ => 2
        };
        var specs = new List<TensorSpec>();
        var data = new List<byte[]>();
        bool logic = kind is OperationKind.Not or OperationKind.And or OperationKind.Or or OperationKind.Xor;
        foreach (var input in schema.Inputs)
        {
            if (input.Out) continue;
            if (input.Nullable && schema.Name != "linear" && kind is not (OperationKind.BatchNormalization or OperationKind.LayerNormalization
                or OperationKind.RMSNormalization or OperationKind.ConvTranspose)) continue;
            if (kind == OperationKind.LayerNormalization && input.Name == "bias") continue;
            bool boolean = logic || input.Name is "condition" or "mask";
            int dimensions = schema.Name == "mv" && input.Position == 1 ? 1 : rank;
            if ((schema.Name == "linear" || kind == OperationKind.ConvTranspose) && input.Name == "bias") dimensions = 1;
            if (kind is OperationKind.Where or OperationKind.ExpandLike && input.Name == "value") dimensions = 0;
            if (kind is OperationKind.Gather or OperationKind.GatherElements && input.Position > 0)
            {
                specs.Add(new(ScalarType.Int64, kind == OperationKind.Gather ? [1] : [1, 1]));
                data.Add(BitConverter.GetBytes(0L));
                continue;
            }
            if (kind is OperationKind.PRelu or OperationKind.LayerNormalization or OperationKind.RMSNormalization or
                OperationKind.BatchNormalization && input.Position >= 1) dimensions = 1;
            specs.Add(new(boolean ? ScalarType.Bool : ScalarType.Float32, Enumerable.Repeat(1L, dimensions).ToArray()));
            data.Add(boolean ? [1] : BitConverter.GetBytes(kind == OperationKind.Acosh ? 2f : .5f));
            if (input.List || schema is { Name: "einsum", Overload: "sublist" })
            {
                specs.Add(specs[0]);
                data.Add(data[0]);
            }
        }
        var values = new List<AtenArgument>();
        if (schema is { Name: "einsum", Overload: "sublist" })
            values.Add(new AtenText("equation", "AB,BC->AC"));
        foreach (var attribute in schema.Attributes.Where(a => a.Required))
        {
            string key = attribute.Name;
            AtenArgument argument = key switch
            {
                "equation" when kind == OperationKind.Einsum => new AtenText(key, "ij,jk->ik"),
                "n" when kind == OperationKind.MatrixPower => new AtenInteger(key, 3),
                "scale" when kind == OperationKind.FakeQuantize => new AtenNumber(key, .125),
                "zero_point" when kind == OperationKind.FakeQuantize => new AtenInteger(key, 3),
                "quant_min" when kind == OperationKind.FakeQuantize => new AtenInteger(key, 0),
                "quant_max" when kind == OperationKind.FakeQuantize => new AtenInteger(key, 7),
                "dim" or "source" or "destination" when attribute.List => new AtenIntegers(key, [0]),
                "start" or "index" when kind == OperationKind.Slice => new AtenInteger(key, 0),
                "length" when kind == OperationKind.Slice => new AtenInteger(key, 1),
                "upscale_factor" or "downscale_factor" => new AtenInteger(key, 1),
                "value" or "fill_value" when kind is OperationKind.Where or OperationKind.ExpandLike =>
                    new AtenNumber(key, .5),
                "dim" or "dim0" or "axis0" or "source" or "decimals" => new AtenInteger(key, 0),
                "dim1" or "axis1" or "destination" or "groups" => new AtenInteger(key, 1),
                "dims" when schema.Name == "tile" => new AtenIntegers(key, [1, 1]),
                "dims" => new AtenIntegers(key, [1, 0]),
                "stride" when kind == OperationKind.Reshape => new AtenIntegers(key, [1, 1]),
                "repeats" when attribute.List => new AtenIntegers(key, [1, 1]),
                "repeats" => new AtenInteger(key, 1),
                "size" or "shape" => new AtenIntegers(key, [1, 1]),
                "sizes" or "normalized_shape" => new AtenIntegers(key, [1]),
                "momentum" => new AtenNumber(key, .1),
                "eps" => new AtenNumber(key, 1e-5),
                "keepdim" or "half_to_float" or "transposed" or "benchmark" or "deterministic" or
                    "cudnn_enabled" or "allow_tf32" or "training" => new AtenFlag(key, false),
                "dtype" => new AtenType(key, ScalarType.Float32),
                "p" => new AtenNumber(key, 2),
                "rounding_mode" => new AtenNone(key),
                "padding" when attribute.Type == "str" => new AtenText(key, "valid"),
                "mode" when kind == OperationKind.Pad => new AtenInteger(key, 3),
                "align_corners" when kind == OperationKind.Resize => new AtenFlag(key, false),
                "scale_factors" when kind == OperationKind.Resize => new AtenNone(key),
                "pad" or "padding" when kind == OperationKind.Pad => new AtenIntegers(key, new long[2 * (rank - 2)]),
                "padding" or "output_padding" => new AtenIntegers(key, new long[spatial]),
                "stride" or "dilation" or "kernel_size" or "output_size" =>
                    new AtenIntegers(key, Enumerable.Repeat(1L, rank - 2).ToArray()),
                "self" or "other" or "exponent" when logic => new AtenFlag(key, true),
                "self" or "other" or "exponent" or "min" or "max" or "weight" => new AtenNumber(key, .5),
                _ => throw new InvalidDataException($"Missing attribute sample {key}.")
            };
            values.Add(argument);
        }
        if (kind == OperationKind.Flatten) values.Add(new AtenInteger("start_dim", 1));
        if (schema.Name == "take_along_dim") values.Add(new AtenInteger("dim", 1));
        if (schema.Name is "clamp" or "clip" or "clamp_" or "clip_")
            values.AddRange([new AtenInteger("min", 0), new AtenInteger("max", 1)]);
        if (schema.WritesState)
        {
            ExerciseWrite(executor, schema, kind, specs, data, new(values.ToArray()));
            return;
        }
        var binding = AtenOperations.BindCall(schema, specs, new(values.ToArray()), internalView: true);
        if (binding.Operation.Kind != kind) throw new InvalidDataException("Resolved a different kind.");
        foreach (var scalar in binding.Constants)
        {
            specs.Add(new(scalar.Type, []));
            data.Add(scalar.Bytes);
        }
        var steps = new List<RegionStep> { new(binding.Operation, [.. binding.Operands]) };
        if (AtenOperations.MayAliasInput(schema)) steps.Add(new(new TensorOperation(OperationKind.Identity), [specs.Count]));
        var program = new InfiniteGPU.Runtime.TensorRegion(specs, steps, [specs.Count + steps.Count - 1], 4096);
        var result = executor.Execute(program, data, default, default).Tensors.Single();
        if (result.Length != binding.Result.Bytes) throw new InvalidDataException("Incorrect output size.");
        CheckValue(kind, result, schema.Name);
    }

    // Each input contains one 0.5 or true, except Acosh (2). The scalar reference
    // is independent of the graph emitter, the backend and ATen itself.
    private static void CheckValue(OperationKind kind, byte[] result, string name)
    {
        const double x = .5;
        double expected = kind switch
        {
            OperationKind.Acos => Math.Acos(x),
            OperationKind.Acosh => Math.Acosh(2),
            OperationKind.Asin => Math.Asin(x),
            OperationKind.Asinh => Math.Asinh(x),
            OperationKind.Atan => Math.Atan(x),
            OperationKind.Atanh => Math.Atanh(x),
            OperationKind.Ceil or OperationKind.Sign or OperationKind.Softmax or OperationKind.Div or
                OperationKind.Add or OperationKind.FloorDivide or OperationKind.TruncateDivide => 1,
            OperationKind.Cos => Math.Cos(x),
            OperationKind.Cosh => Math.Cosh(x),
            OperationKind.BesselK0 => .924419071227665,
            OperationKind.BesselK1 => 1.6564411200033025,
            OperationKind.ScaledBesselK0 => 1.524109385773908,
            OperationKind.ScaledBesselK1 => 2.731009708211788,
            OperationKind.BesselI0 => 1.0634833707413236,
            OperationKind.BesselI1 => .2578943053908963,
            OperationKind.ScaledBesselI0 => .6450352704491501,
            OperationKind.ScaledBesselI1 => .1564208031848717,
            OperationKind.InverseErf => .4769362762044699,
            OperationKind.NormalQuantile => 0,
            OperationKind.Entropy => .5 * Math.Log(2),
            OperationKind.Erfc => .4795001221869535,
            OperationKind.Erfcx => .6156903441929259,
            OperationKind.NormalCdf => .6914624612740131,
            OperationKind.LogNormalCdf => Math.Log(.6914624612740131),
            OperationKind.Erf => .5204998778130465,
            OperationKind.Exp => Math.Exp(x),
            OperationKind.Floor or OperationKind.Round or OperationKind.Sub or OperationKind.Mod or
                OperationKind.LogSoftmax or OperationKind.Shrink or OperationKind.Remainder => 0,
            OperationKind.Log => Math.Log(x),
            OperationKind.LogGamma => Math.Log(Math.PI) / 2,
            OperationKind.Log2 => Math.Log2(x),
            OperationKind.Log10 => Math.Log10(x),
            OperationKind.Rsqrt => 1 / Math.Sqrt(x),
            OperationKind.Trunc => Math.Truncate(x),
            OperationKind.Frac => x - Math.Truncate(x),
            OperationKind.AddCMul => x + x * x,
            OperationKind.AddCDiv => x + 1,
            OperationKind.Lerp => x,
            OperationKind.ExpandLike when name is "zero" or "zero_" or "zeros_like" or
                "_foreach_zero" or "_foreach_zero_" => 0,
            OperationKind.ExpandLike when name == "ones_like" => 1,
            OperationKind.NumericMask => name is "eq" or "ge" or "greater_equal" or "le" or "less_equal" ? 1 : 0,
            OperationKind.NotEqual => 0,
            OperationKind.IsFinite => 1,
            OperationKind.LogAddExp => x + Math.Log(2),
            OperationKind.LogAddExp2 => x + 1,
            OperationKind.Heaviside => 1,
            OperationKind.Hypot => Math.Sqrt(2 * x * x),
            OperationKind.Deg2Rad => x * Math.PI / 180,
            OperationKind.Rad2Deg => x * 180 / Math.PI,
            OperationKind.LogSigmoid => -Math.Log(1 + Math.Exp(-x)),
            OperationKind.Logit => Math.Log(x / (1 - x)),
            OperationKind.Sinc => Math.Sin(Math.PI * x) / (Math.PI * x),
            OperationKind.Log1P => Math.Log(1 + x),
            OperationKind.ExpM1 => Math.Exp(x) - 1,
            OperationKind.XLogY => x * Math.Log(x),
            OperationKind.XLog1PY => x * Math.Log(1 + x),
            OperationKind.Neg => -x,
            OperationKind.Reciprocal => 1 / x,
            OperationKind.Sigmoid => 1 / (1 + Math.Exp(-x)),
            OperationKind.Sin => Math.Sin(x),
            OperationKind.Sinh => Math.Sinh(x),
            OperationKind.Pow when name is "exp2" or "special_exp2" => Math.Pow(2, x),
            OperationKind.Sqrt or OperationKind.Pow => Math.Sqrt(x),
            OperationKind.Softplus => Math.Log(1 + Math.Exp(x)),
            OperationKind.Gelu => .3457312306370131,
            OperationKind.Swish => x / (1 + Math.Exp(-x)),
            OperationKind.Gemm or OperationKind.ConvTranspose => x * x + x,
            OperationKind.LayerNormalization => 0,
            OperationKind.RMSNormalization => x * x / Math.Sqrt(x * x + 1.1920929e-7),
            OperationKind.Tan => Math.Tan(x),
            OperationKind.Tanh => Math.Tanh(x),
            OperationKind.Mul or OperationKind.MatMul or OperationKind.Einsum or OperationKind.Conv => x * x,
            OperationKind.MatrixPower => x * x * x,
            OperationKind.HardSigmoid => x / 6 + .5,
            OperationKind.HardSwish => x * (x / 6 + .5),
            OperationKind.Selu => 1.05070098735548 * x,
            OperationKind.Mish => x * Math.Tanh(Math.Log(1 + Math.Exp(x))),
            OperationKind.Equal or OperationKind.GreaterOrEqual or OperationKind.LessOrEqual or OperationKind.And or
                OperationKind.Or => 1,
            OperationKind.Greater or OperationKind.Less or OperationKind.Not or OperationKind.Xor or
                OperationKind.IsNaN or OperationKind.IsInf => 0,
            _ => x
        };
        if (kind is OperationKind.Not or OperationKind.IsNaN or OperationKind.IsInf or
            OperationKind.IsFinite or OperationKind.NotEqual or
            >= OperationKind.Equal and <= OperationKind.Xor)
        {
            if (result.Length != 1 || result[0] != expected) throw new InvalidDataException("Incorrect predicate.");
            return;
        }
        if (result.Length != (kind == OperationKind.Concat ? 8 : 4)) throw new InvalidDataException("Incorrect shape.");
        foreach (var value in MemoryMarshal.Cast<byte, float>(result))
            if (!(Math.Abs(value - expected) < 1e-6)) throw new InvalidDataException($"Expected {expected}, got {value}.");
    }

    private static void NegativeChecks()
    {
        TensorSpec x = new(ScalarType.Float32, [2, 2]);
        Reject("add_", "Tensor", [x, x]);
        Reject("add", "Tensor", [x, x], new AtenInteger("alpha", 2));
        Reject("add", "Tensor", [x, x], new AtenInteger("alpha", 1), new AtenInteger("alpha", 1));
        Reject("add", "Scalar", [x, x], new AtenNumber("other", .5));
        Reject("add", "Scalar", [x], new AtenNumber("other", double.NaN));
        Reject("div", "Tensor_mode", [x, x], new AtenText("rounding_mode", "ceil"));
        Reject("divide", "Tensor_mode", [x, x], new AtenText("rounding_mode", "Floor"));
        Reject("addmm", "", [x, x, x], new AtenInteger("beta", 0));
        Reject("gelu", "", [x], new AtenText("approximate", "other"));
        Reject("clamp", "", [x], new AtenInteger("min", 4), new AtenInteger("max", 1));
        Reject("softplus", "", [x], new AtenNumber("threshold", 5));
        Reject("max_pool2d", "", [new(ScalarType.Float32, [1, 1, 4, 4])],
            new AtenIntegers("kernel_size", [2]), new AtenFlag("ceil_mode", true));
        Reject("sum", "dim_IntList", [x], new AtenIntegers("dim", [1, -1]));
        Reject("sum", "", [x], new AtenType("dtype", ScalarType.Float64));
        Reject("permute", "", [x], new AtenIntegers("dims", [1, 0]));
        Reject("max", "dim", [x], new AtenInteger("dim", 2));
        Reject("min", "dim", [x], new AtenInteger("dim", -3));
        Reject("max", "dim_max", [x, x, new(ScalarType.Int64, [2])], new AtenInteger("dim", 1));
        Reject("rrelu", "", [x], new AtenFlag("training", true));
        Reject("elu", "", [x], new AtenNumber("input_scale", 2));
        Reject("adaptive_avg_pool2d", "", [new(ScalarType.Float32, [1, 3, 5, 5])], new AtenIntegers("output_size", [2, 2]));
        Reject("prelu", "", [new(ScalarType.Float32, [1, 3, 3, 3]), new(ScalarType.Float32, [3])]);
        Reject("bmm", "", [x, x]);
        Reject("bmm", "", [new(ScalarType.Float32, [2, 3, 4]), new(ScalarType.Float32, [1, 4, 5])]);
        Reject("_grouped_mm", "", [x, x]);
        TensorSpec grouped = new(ScalarType.Float32, [2, 4, 4]);
        Reject("_grouped_mm", "", [grouped, new(ScalarType.Float32, [1, 4, 4])]);
        Reject("_grouped_mm", "", [grouped, new(ScalarType.Float32, [2, 4, 3])]);
        Reject("_grouped_mm", "", [new(ScalarType.Float32, [2, 4, 3]), new(ScalarType.Float32, [2, 3, 4])]);
        Reject("_grouped_mm", "", [grouped, grouped, new(ScalarType.Int32, [2])]);
        Reject("_grouped_mm", "", [grouped, grouped], new AtenType("out_dtype", ScalarType.Float64));
        Reject("mm", "", [x, new(ScalarType.Float32, [2])]);
        Reject("atleast_2d", "", [x]);
        Reject("_unsafe_view", "", [x], new AtenIntegers("size", [4]));
        Reject("_reshape_alias_copy", "", [x], new AtenIntegers("size", [2, 2]), new AtenIntegers("stride", [1, 2]));
        Reject("as_strided_copy", "", [x], new AtenIntegers("size", [2, 2]), new AtenIntegers("stride", [0, 1]));
        Reject("as_strided_copy", "", [x], new AtenIntegers("size", [4]), new AtenIntegers("stride", [1]),
            new AtenInteger("storage_offset", 0));
        Reject("as_strided_copy", "", [x], new AtenIntegers("size", [2]), new AtenIntegers("stride", [1]));
        Reject("repeat", "", [x], new AtenIntegers("repeats", [2]));
        Reject("tile", "", [x], new AtenIntegers("dims", [-1]));
        Reject("repeat_interleave", "self_int", [x], new AtenInteger("repeats", 0));
        Reject("repeat_interleave", "self_int", [new(ScalarType.Float32, [1])],
            new AtenInteger("repeats", 2), new AtenInteger("output_size", 1));
        Reject("conv2d", "", [x, x]);
        Reject("conv2d", "padding", [new(ScalarType.Float32, [1, 1, 3, 3]), new(ScalarType.Float32, [1, 1, 2, 2])],
            new AtenText("padding", "same"), new AtenIntegers("stride", [2]));
        var image = new TensorSpec(ScalarType.Float32, [1, 2, 3, 5]);
        var weights = new TensorSpec(ScalarType.Float32, [2, 3, 3, 2]);
        Reject("conv_transpose1d", "", [image, weights]);
        Reject("conv_transpose2d", "input", [image, weights], new AtenInteger("groups", 3));
        Reject("conv_transpose2d", "input", [image, weights, new(ScalarType.Float32, [3])],
            new AtenInteger("groups", 2));
        Reject("conv_transpose2d", "input", [image, new(ScalarType.Float32, [3, 2, 3, 2])]);
        Reject("conv_transpose2d", "input", [image, weights], new AtenIntegers("output_padding", [1, 0]));
        Reject("conv_transpose2d", "input", [image, weights], new AtenIntegers("output_padding", [0, -1]));
        Reject("slow_conv_transpose2d", "", [image, weights], new AtenIntegers("kernel_size", [2, 3]));

        static void Reject(string name, string overload, TensorSpec[] inputs, params AtenArgument[] args)
        {
            var schema = AtenOperations.Resolve(name, overload) ?? throw new InvalidDataException("Missing test signature.");
            try { AtenOperations.Bind(schema, inputs, new(args)); }
            catch (Exception ex) when (ex is InvalidDataException or NotSupportedException) { return; }
            throw new InvalidDataException($"Unexpectedly accepted {schema.Signature}.");
        }
    }

    private static async Task Pipe(IRegionExecutor executor)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        string name = $"InfiniteGPU.Test.{Guid.NewGuid():N}";
        using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        await Task.WhenAll(server.WaitForConnectionAsync(limit.Token), client.ConnectAsync(limit.Token));
        var serving = FxPipeBroker.ServeAsync(server, server, new FxRegionExecutor(executor, default, 1024), 3, limit.Token);
        var sender = new FxPipeExecutor(client, client);
        var call = new FxAtenCall("conv2d", "", [0, 1, 2], new(new AtenIntegers("stride", [1, 1])));
        var scale = new FxAtenCall("mul", "Scalar", [3], new(new AtenNumber("other", .5)));
        var input = new FxTensor(FxElementType.Float32, [1, 1, 2, 2],
            MemoryMarshal.AsBytes<float>(new float[] { 1, 2, 3, 4 }).ToArray());
        var bias = new FxTensor(FxElementType.Float32, [1], BitConverter.GetBytes(1f));
        var region = new FxRegion(2, 3, [new(FxOp.Aten, 0, Call: call), new(FxOp.Aten, 3, Call: scale),
            new(FxOp.Add, 4, Scalar: .25f)], [5]);
        var result = sender.Execute(region, [input, input, bias], limit.Token).Single();
        var write = region with { Steps = [region.Steps[0], new(FxOp.Aten, 3, Call: scale with { Name = "mul_" }),
            region.Steps[2]] };
        var rewritten = sender.Execute(write, [input, input, bias], limit.Token).Single();
        var create = new FxAtenCall("ones", "", [], new(new AtenIntegers("size", [2, 2])));
        var plan = new FxRegion(3, 0, [new(FxOp.Aten, -1, Call: create), new(FxOp.Neg, 0)], [1]);
        var created = sender.Execute(plan, [], limit.Token).Single();
        client.Dispose();
        await serving;
        if (created.Shape is not [2, 2] || created.Type != FxElementType.Float32 ||
            !MemoryMarshal.Cast<byte, float>(created.Data).SequenceEqual([-1f, -1f, -1f, -1f]))
            throw new InvalidDataException("A standalone zero-input factory did not cross the pipe.");
        if (result.Shape is not [1, 1, 1, 1] || BitConverter.ToSingle(result.Data) != 15.75f ||
            !result.Data.AsSpan().SequenceEqual(rewritten.Data))
            throw new InvalidDataException("Incorrect mixed ATen/FX convolution.");
    }
}
