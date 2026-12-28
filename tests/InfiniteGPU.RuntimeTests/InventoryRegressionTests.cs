using System.Security.Cryptography;
using System.Text;
using Google.Protobuf;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Formats.PyTorch;
using Onnx;
using Xunit;

namespace InfiniteGPU.RuntimeTests;

public sealed class InventoryRegressionTests
{
    // Review the sorted contract ID → adapter diff and run the numerical tests for
    // both frontends before updating this snapshot. An empty value is significant.
    private const string ReviewedInventory = "8FD509BBD90FBA40509213898C71FCD5846FB54DF2E5776E61077ED97D35147B";

    [Fact]
    public void EverySourceSignatureKeepsItsReviewedMappingIncludingUnboundOverloads()
    {
        var entries = new List<string>();
        var aten = new HashSet<(string, string)>();
        foreach (var contract in OperationCatalog.Standard.Enumerate())
        {
            if (contract.Schema is not { } schema) continue;
            bool torch = schema.Domain == "aten";
            var adapter = torch ? AtenOperations.AdapterName(schema) : OnnxOperations.AdapterName(schema);
            if (torch && adapter != null) Assert.True(aten.Add((schema.Name, schema.Overload)));
            entries.Add($"{contract.Id}={adapter}");
        }

        Assert.Equal(4470, entries.Count);
        var bindings = AtenOperations.Signatures.Concat(AtenOperations.ScalarSignatures)
            .Concat(AtenOperations.PropertySignatures).Concat(AtenOperations.TextSignatures)
            .Concat(AtenOperations.CollectionSignatures).Concat(AtenOperations.QuerySignatures)
            .Concat(AtenOperations.DiagnosticSignatures).Concat(AtenOperations.FileSignatures)
            .Concat(AtenOperations.DualSignatures)
            .Concat(AtenOperations.AutogradSignatures)
            .Concat(AtenOperations.DimensionSignatures).Concat(AtenOperations.ControlSignatures).ToArray();
        Assert.True(aten.SetEquals(bindings), "An ATen overload was registered without a matching adapter.");
        Assert.Equal(aten.Count, bindings.Length);
        entries.Sort(StringComparer.Ordinal);
        var snapshot = Encoding.UTF8.GetBytes(string.Join('\n', entries));
        Assert.Equal(ReviewedInventory, Convert.ToHexString(SHA256.HashData(snapshot)));
    }

    [Fact]
    public void EveryAdvertisedOnnxRevisionBindsAValidCallAndRejectsAnUnknownAttribute()
    {
        var covered = new HashSet<OperationKind>();
        foreach (var schema in LibrarySchemas.Standard.EnumerateSignatures())
        {
            if (OnnxOperations.Kind(schema) is not { } kind) continue;
            if (kind == OperationKind.RandomSample)
            {
                SamplingTests.CheckBinding(schema);
                covered.Add(kind);
                continue;
            }
            if (InfiniteGPU.Runtime.ControlFlow.Supports(kind))
            {
                ControlFlowTests.CheckBinding(schema, kind);
                covered.Add(kind);
                continue;
            }
            if (EarlyOperatorTests.IsEarlier(schema))
            {
                EarlyOperatorTests.Verify(schema, kind);
                covered.Add(kind);
                continue;
            }
            var node = new NodeProto { OpType = schema.Name, Output = { "result" } };
            var opset = Math.Max(OnnxOperations.MinimumOpset, schema.Since!.Value);
            var count = kind switch
            {
                OperationKind.Constant => 0,
                OperationKind.Range => 3,
                OperationKind.Where or OperationKind.Attention or OperationKind.RotaryEmbedding or OperationKind.GroupNormalization or
                    OperationKind.InstanceNormalization or OperationKind.ScatterND or OperationKind.ScatterElements => 3,
                OperationKind.Gemm when opset < 11 => 3,
                OperationKind.NegativeLogLikelihoodLoss or OperationKind.SoftmaxCrossEntropyLoss => 2,
                OperationKind.Col2Im or OperationKind.OneHot => 3,
                OperationKind.RNN or OperationKind.GRU or OperationKind.LSTM => 3,
                OperationKind.AffineGrid or OperationKind.GridSample or OperationKind.ReverseSequence => 2,
                OperationKind.MaxRoiPool => 2,
                OperationKind.RoiAlign => 3,
                OperationKind.STFT => 2,
                OperationKind.MelWeightMatrix => 5,
                OperationKind.TensorScatter => 3,
                OperationKind.DeformConv => 3,
                OperationKind.NonMaxSuppression => 3,
                OperationKind.Compress => 2,
                OperationKind.MaxUnpool => 2,
                OperationKind.TopK when opset >= 10 => 2,
                OperationKind.Pad when schema.Name == "CenterCropPad" => 2,
                OperationKind.BatchNormalization => 5,
                OperationKind.QuantizeLinear or OperationKind.DequantizeLinear => 2,
                OperationKind.QLinearConv or OperationKind.QLinearMatMul => 8,
                OperationKind.ConvInteger or OperationKind.MatMulInteger => 2,
                OperationKind.BitwiseAnd or OperationKind.BitwiseOr or OperationKind.BitwiseXor or OperationKind.BitShift => 2,
                OperationKind.LayerNormalization or OperationKind.RMSNormalization or
                    OperationKind.Gather or OperationKind.GatherElements or OperationKind.GatherND or OperationKind.Reshape or
                    OperationKind.CastLike or OperationKind.CumSum or OperationKind.CumProd or OperationKind.Tile or OperationKind.Expand or OperationKind.Unsqueeze => 2,
                >= OperationKind.Add and <= OperationKind.Xor or OperationKind.MatMul or
                    OperationKind.Conv or OperationKind.ConvTranspose or OperationKind.PRelu or OperationKind.Mod or OperationKind.Concat or
                    OperationKind.Sum or OperationKind.Mean or OperationKind.Gemm or OperationKind.Einsum => 2,
                _ => 1
            };
            for (int i = 0; i < count; ++i) node.Input.Add($"arg{i}");
            if (kind == OperationKind.MaxRoiPool)
                node.Attribute.Add(new AttributeProto { Name = "pooled_shape",
                    Type = AttributeProto.Types.AttributeType.Ints, Ints = { 2, 3 } });
            if (kind == OperationKind.BitShift)
                node.Attribute.Add(new AttributeProto { Name = "direction", Type = AttributeProto.Types.AttributeType.String,
                    S = ByteString.CopyFromUtf8("LEFT") });
            if (kind == OperationKind.Einsum)
                node.Attribute.Add(new AttributeProto { Name = "equation", Type = AttributeProto.Types.AttributeType.String,
                    S = ByteString.CopyFromUtf8("ij,jk->ik") });
            if (kind is OperationKind.Cast or OperationKind.BitCast)
                node.Attribute.Add(new AttributeProto { Name = "to", Type = AttributeProto.Types.AttributeType.Int, I = 1 });
            if (kind == OperationKind.DynamicQuantizeLinear)
            {
                node.Output.Add("scale");
                node.Output.Add("zero_point");
            }
            if (kind == OperationKind.TopK)
            {
                node.Output.Add("indices");
                if (opset < 10)
                    node.Attribute.Add(new AttributeProto { Name = "k", Type = AttributeProto.Types.AttributeType.Int, I = 1 });
            }
            if (kind is OperationKind.Concat or OperationKind.Mod)
                node.Attribute.Add(new AttributeProto
                {
                    Name = kind == OperationKind.Concat ? "axis" : "fmod",
                    Type = AttributeProto.Types.AttributeType.Int, I = 1
                });

            if (kind == OperationKind.LRN)
                node.Attribute.Add(new AttributeProto { Name = "size", Type = AttributeProto.Types.AttributeType.Int, I = 3 });
            if (kind is OperationKind.AveragePool or OperationKind.MaxPool or OperationKind.LpPool or OperationKind.MaxUnpool)
                node.Attribute.Add(new AttributeProto { Name = "kernel_shape",
                    Type = AttributeProto.Types.AttributeType.Ints, Ints = { 2, 2 } });
            if (kind == OperationKind.GroupNormalization)
                node.Attribute.Add(new AttributeProto { Name = "num_groups",
                    Type = AttributeProto.Types.AttributeType.Int, I = 2 });
            if (kind is OperationKind.DepthToSpace or OperationKind.SpaceToDepth)
                node.Attribute.Add(new AttributeProto { Name = "blocksize",
                    Type = AttributeProto.Types.AttributeType.Int, I = 2 });
            TensorProto?[]? slices = null;
            TensorProto?[]? padding = null;
            TensorProto?[]? resize = null;
            if (kind == OperationKind.Resize)
            {
                var scales = new TensorProto { Name = "scales", DataType = 1, Dims = { 4 }, FloatData = { 1, 1, 2, 2 } };
                if (schema.Name == "Upsample" && opset == 7)
                    node.Attribute.Add(new AttributeProto { Name = "scales",
                        Type = AttributeProto.Types.AttributeType.Floats, Floats = { scales.FloatData } });
                else if (opset <= 10) resize = [scales];
                else
                {
                    node.Input.Add("roi");
                    resize = [new TensorProto { Name = "roi", DataType = 1, Dims = { 8 },
                        FloatData = { 0, 0, 0, 0, 1, 1, 1, 1 } }, scales];
                }
                if (resize != null) node.Input.Add("scales");
            }
            if (schema.Name == "Pad")
            {
                if (opset < 11)
                    node.Attribute.Add(new AttributeProto { Name = "pads", Type = AttributeProto.Types.AttributeType.Ints,
                        Ints = { 0, 0, 1, 2, 0, 0, 1, 1 } });
                else
                {
                    node.Input.Add("pads");
                    padding = [new TensorProto { Name = "pads", Dims = { 8 }, DataType = (int)TensorProto.Types.DataType.Int64,
                        Int64Data = { 0, 0, 1, 2, 0, 0, 1, 1 } }];
                }
            }
            if (schema.Name == "Split")
            {
                node.Output.Add("second");
                if (opset >= 18)
                    node.Attribute.Add(new AttributeProto { Name = "num_outputs", Type = AttributeProto.Types.AttributeType.Int, I = 2 });
            }
            else if (kind == OperationKind.Slice)
            {
                if (opset < 10)
                {
                    node.Attribute.Add(new AttributeProto { Name = "starts", Type = AttributeProto.Types.AttributeType.Ints,
                        Ints = { 0, 0, 0, 0 } });
                    node.Attribute.Add(new AttributeProto { Name = "ends", Type = AttributeProto.Types.AttributeType.Ints,
                        Ints = { 2, 2, 2, 2 } });
                }
                else
                {
                    node.Input.Add("start");
                    node.Input.Add("end");
                    slices = [new TensorProto { Name = "start", Dims = { 4 }, DataType = (int)TensorProto.Types.DataType.Int64,
                        Int64Data = { 0, 0, 0, 0 } }, new TensorProto { Name = "end", Dims = { 4 },
                        DataType = (int)TensorProto.Types.DataType.Int64, Int64Data = { 2, 2, 2, 2 } }];
                }
            }
            if (kind == OperationKind.Unsqueeze && opset < 13)
            {
                node.Input.RemoveAt(--count);
                node.Attribute.Add(new AttributeProto { Name = "axes", Type = AttributeProto.Types.AttributeType.Ints,
                    Ints = { 0 } });
            }
            if (RecurrentLayer.Supports(kind))
                node.Attribute.Add(new AttributeProto { Name = "hidden_size", Type = AttributeProto.Types.AttributeType.Int, I = 1 });
            if (kind == OperationKind.Constant)
                node.Attribute.Add(new AttributeProto { Name = "value", Type = AttributeProto.Types.AttributeType.Tensor,
                    T = new TensorProto { DataType = 1, FloatData = { 2 } } });
            schema.CheckCall(node.Input, node.Output, node.Attribute.Select(attribute => attribute.Name));
            int rank = kind is OperationKind.Gemm or OperationKind.Einsum or OperationKind.Softmax or OperationKind.LogSoftmax or
                OperationKind.Hardmax ? 2 : 4;
            TensorProto? parameter = kind is OperationKind.Reshape or OperationKind.Expand ||
                kind == OperationKind.TopK && opset >= 10 || kind == OperationKind.Unsqueeze && opset >= 13
                ? new TensorProto { Name = "arg1", Dims = { 1 }, DataType = (int)TensorProto.Types.DataType.Int64,
                    Int64Data = { 1 } } : null;
            if (kind is OperationKind.CumSum or OperationKind.CumProd)
                parameter = new TensorProto { Name = "arg1", DataType = (int)ScalarType.Int64, Int64Data = { 1 } };
            if (kind == OperationKind.Tile || schema.Name == "CenterCropPad")
                parameter = new TensorProto { Name = "arg1", Dims = { rank }, DataType = (int)ScalarType.Int64,
                    Int64Data = { 1, 1, 2, 3 } };
            if (RecurrentLayer.Supports(kind)) rank = 3;
            if (kind == OperationKind.EyeLike) rank = 2;
            if (SignalWindow.Supports(kind))
            {
                rank = 0;
                parameter = new() { Name = "arg0", DataType = (int)ScalarType.Int64, Int64Data = { 8 } };
            }
            if (kind == OperationKind.ConstantOfShape)
            {
                rank = 1;
                parameter = new() { Name = "arg0", Dims = { 2 }, DataType = (int)ScalarType.Int64,
                    Int64Data = { 3, 5 } };
            }
            if (kind == OperationKind.OneHot)
                parameter = new() { Name = "arg1", DataType = (int)ScalarType.Int64, Int64Data = { 3 } };
            if (kind == OperationKind.AffineGrid)
            {
                rank = 3;
                parameter = new() { Name = "arg1", Dims = { 4 }, DataType = (int)ScalarType.Int64,
                    Int64Data = { 1, 1, 3, 5 } };
            }
            TensorProto?[]? columns = null;
            if (kind == OperationKind.Col2Im)
            {
                rank = 3;
                columns =
                [
                    new() { Name = "arg1", Dims = { 2 }, DataType = (int)ScalarType.Int64, Int64Data = { 3, 3 } },
                    new() { Name = "arg2", Dims = { 2 }, DataType = (int)ScalarType.Int64, Int64Data = { 2, 2 } }
                ];
            }
            TensorProto?[]? sources = null;
            if (kind == OperationKind.NonMaxSuppression)
            {
                rank = 3;
                sources = [null, null, new TensorProto { Name = "arg2", DataType = 7, Int64Data = { 1 } }];
            }
            if (kind == OperationKind.MelWeightMatrix)
            {
                rank = 0;
                sources = MelFilterTests.Parameters(node, new MelFilterBank(8, 63, 16000, 100, 6000));
            }
            if (kind == OperationKind.STFT)
            {
                rank = 3;
                sources = [null, new TensorProto { Name = "arg1", DataType = 7, Int64Data = { 2 } }];
            }
            if (kind == OperationKind.Range)
                sources = [.. new long[] { 1, 5, 2 }.Select((v, j) =>
                    new TensorProto { Name = $"arg{j}", DataType = 7, Int64Data = { v } })];
            var operation = OnnxOperations.Normalize(node, opset, rank, parameter, slices, padding, resize, columns,
                [8, 8, 8, 8], sourceParameters: sources);
            Assert.True(operation?.Kind == kind, $"{schema.Name}@{opset} did not bind to {kind}.");
            Assert.True(operation.Accepts(kind == OperationKind.NonMaxSuppression ? 2 :
                kind is OperationKind.Range or OperationKind.Constant or
                OperationKind.STFT or OperationKind.MelWeightMatrix ? 1 :
                columns != null ? count - 2 : parameter == null || SignalWindow.Supports(kind) ||
                kind == OperationKind.ConstantOfShape ? count : count - 1));
            covered.Add(kind);
            node.Attribute.Add(new AttributeProto { Name = "unrecognized", Type = AttributeProto.Types.AttributeType.Int, I = 1 });
            Assert.Null(OnnxOperations.Normalize(node, opset, rank, parameter, slices, padding, resize, columns,
                [8, 8, 8, 8], sourceParameters: sources));
        }
        // These operations are emitted as compositions at opset 18. No ONNX
        // signature admits their ATen names as a single standard operator.
        Assert.Equal([OperationKind.Rsqrt, OperationKind.Log2, OperationKind.Log10, OperationKind.Trunc, OperationKind.Frac,
            OperationKind.AddCMul, OperationKind.AddCDiv, OperationKind.Lerp, OperationKind.Deg2Rad,
            OperationKind.Rad2Deg, OperationKind.LogSigmoid, OperationKind.Sinc, OperationKind.Log1P,
            OperationKind.ExpM1, OperationKind.Logit, OperationKind.XLogY, OperationKind.XLog1PY, OperationKind.ExpandLike,
            OperationKind.ChannelShuffle, OperationKind.NumericMask, OperationKind.NotEqual, OperationKind.IsFinite,
            OperationKind.LogAddExp, OperationKind.LogAddExp2, OperationKind.Hypot, OperationKind.Heaviside,
            OperationKind.FMin, OperationKind.FMax, OperationKind.Remainder, OperationKind.FloorDivide,
            OperationKind.TruncateDivide, OperationKind.ReduceAll, OperationKind.ReduceAny, OperationKind.NaNSum,
            OperationKind.NaNMean, OperationKind.Variance, OperationKind.StandardDeviation,
            OperationKind.OrthogonalPolynomial, OperationKind.RepeatInterleave,
            OperationKind.ThresholdGradient, OperationKind.LeakyReluGradient, OperationKind.HardTanhGradient,
            OperationKind.HardSigmoidGradient, OperationKind.HardSwishGradient, OperationKind.ShrinkGradient,
            OperationKind.SigmoidGradient, OperationKind.TanhGradient, OperationKind.SwishGradient,
            OperationKind.SoftplusGradient, OperationKind.MishGradient, OperationKind.EluGradient,
            OperationKind.EluResultGradient, OperationKind.GeluGradient, OperationKind.TanhGeluGradient,
            OperationKind.OuterProduct, OperationKind.AddOuterProduct, OperationKind.AddMatrixVector,
            OperationKind.AddBatchProduct, OperationKind.AddBatchSum, OperationKind.AddRelu, OperationKind.Threshold,
            OperationKind.ReplaceNonFinite, OperationKind.TensorClamp, OperationKind.AbsoluteLoss,
            OperationKind.SquaredLoss, OperationKind.HuberLoss, OperationKind.SmoothL1Loss,
            OperationKind.SquaredLossGradient, OperationKind.HuberLossGradient, OperationKind.SmoothL1LossGradient,
            OperationKind.SoftmaxGradient, OperationKind.LogSoftmaxGradient,
            OperationKind.Glu, OperationKind.GluGradient, OperationKind.GluTangent, OperationKind.Extrema,
            OperationKind.Diagonal, OperationKind.DiagonalEmbedding, OperationKind.DiagonalScatter,
            OperationKind.Trace, OperationKind.TraceGradient, OperationKind.FakeQuantize, OperationKind.FakeQuantizeGradient,
            OperationKind.SlidingWindow, OperationKind.WindowGradient, OperationKind.Im2Col,
            OperationKind.Stack, OperationKind.Roll, OperationKind.Rot90, OperationKind.NegativeLogLikelihoodGradient,
            OperationKind.PaddingGradient, OperationKind.SafeSoftmax, OperationKind.MaskedSoftmax, OperationKind.MaskedSoftmaxGradient,
            OperationKind.MatrixPower, OperationKind.ResizeGradient, OperationKind.AveragePoolGradient,
            OperationKind.GatherGradient, OperationKind.GatherElementsGradient, OperationKind.IsIn,
            OperationKind.LayerNormalizationGradient, OperationKind.AttentionProjection, OperationKind.SelfAttention,
            OperationKind.PadSequence, OperationKind.TransformerEncoderLayer, OperationKind.AxisRange,
            OperationKind.SliceScatter, OperationKind.SliceGradient, OperationKind.GroupNormalizationGradient,
            OperationKind.WeightNormalization, OperationKind.WeightNormalizationGradient,
            OperationKind.EuclideanDistance, OperationKind.PairwiseDistance, OperationKind.CosineSimilarity,
            OperationKind.DistanceMatrix, OperationKind.CondensedDistance, OperationKind.DistanceMatrixGradient,
            OperationKind.CondensedDistanceGradient, OperationKind.BinaryLogitsLoss, OperationKind.SoftMarginLoss,
            OperationKind.SoftMarginGradient, OperationKind.HingeEmbeddingLoss, OperationKind.MarginRankingLoss,
            OperationKind.KullbackLeiblerLoss, OperationKind.PoissonLoss, OperationKind.CosineEmbeddingLoss,
            OperationKind.TripletMarginLoss, OperationKind.CrossProduct, OperationKind.KroneckerProduct,
            OperationKind.BilinearProduct, OperationKind.MultiDot, OperationKind.ColumnNorm,
            OperationKind.SliceRenorm, OperationKind.Vandermonde, OperationKind.ActivatedGemm, OperationKind.IndexedMaxPool,
            OperationKind.IndexedMaxPoolGradient, OperationKind.CumulativeExtrema,
            OperationKind.BartlettWindow, OperationKind.KaiserWindow, OperationKind.SearchSorted, OperationKind.Quantile,
            OperationKind.OrderStatistics, OperationKind.Erfc, OperationKind.Erfcx, OperationKind.NormalCdf,
            OperationKind.LogNormalCdf, OperationKind.EmbeddingBag, OperationKind.EmbeddingBagGradient,
            OperationKind.BesselI0, OperationKind.BesselI1, OperationKind.ScaledBesselI0, OperationKind.ScaledBesselI1,
            OperationKind.BesselK0, OperationKind.BesselK1, OperationKind.ScaledBesselK0, OperationKind.ScaledBesselK1,
            OperationKind.BatchNormalizationGradient, OperationKind.InverseErf, OperationKind.NormalQuantile, OperationKind.Entropy,
            OperationKind.MeshGrid, OperationKind.FlattenDense, OperationKind.CartesianProduct, OperationKind.BlockDiagonal,
            OperationKind.ChunkConcat, OperationKind.LinearAlgebra, OperationKind.Fourier,
            .. Enum.GetValues<OperationKind>().Where(o => o is <= OperationKind.LogitGradient && SpecialArithmetic.Supports(o)),
            .. Enum.GetValues<OperationKind>().Where(k => k != OperationKind.ReduceXor && TensorSeries.Supports(k)),
            OperationKind.LinearSpace, OperationKind.LogSpace, OperationKind.FiniteDifference,
            .. Enum.GetValues<OperationKind>().Where(InfiniteGPU.Runtime.ObjectiveProbe.Supports),
            OperationKind.Histogram, OperationKind.BinCount, OperationKind.Covariance, OperationKind.Correlation,
            OperationKind.MarginObjective, OperationKind.MarginGradient, OperationKind.MarginTargets, OperationKind.FractionalPool,
            OperationKind.SegmentReduction, OperationKind.SegmentGradient, OperationKind.EmbeddingRenorm,
            OperationKind.ProductGradient, OperationKind.ConvolutionGradient, OperationKind.Frexp,
            OperationKind.RMSNormalizationGradient, OperationKind.GridSampleGradient, OperationKind.AffineGridGradient,
            OperationKind.GluGradientTangent, OperationKind.RReluGradient, OperationKind.CellUpdate, OperationKind.CellAdjoint,
            OperationKind.CtcLoss, OperationKind.CtcGradient, OperationKind.OptimizerStep, OperationKind.GradientScale,
            OperationKind.CombinedConvolution, OperationKind.ReduceXor, OperationKind.GammaGradient, OperationKind.DirichletGradient,
            OperationKind.SobolSequence, OperationKind.CounterRandom, OperationKind.RecurrentGradient],
            Enum.GetValues<OperationKind>().Except(covered));
    }
}
