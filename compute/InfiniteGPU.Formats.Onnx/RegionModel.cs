using Google.Protobuf;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;
using Onnx;
using AttributeKind = Onnx.AttributeProto.Types.AttributeType;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.Formats.Onnx;

/// <summary>Only emits vetted portable operators. No custom domains, external paths, or model-supplied code.</summary>
public static partial class RegionModel
{
    public static byte[] Compile(Region region, CancellationToken cancellation)
        => Compile(region, cancellation, directMl: false);

    public static byte[] Compile(Region region, CancellationToken cancellation, bool directMl,
        bool expandRecurrent = false) => Build(region, cancellation, directMl, expandRecurrent).ToByteArray();

    public static ModelProto Build(Region region, CancellationToken cancellation, bool directMl = false,
        bool expandRecurrent = false)
    {
        cancellation.ThrowIfCancellationRequested();
        if ((directMl || expandRecurrent) && !RecurrentPlan.CanExpand(region, directMl && !expandRecurrent))
            throw new NotSupportedException("The recurrent expansion exceeds its budget.");
        var graph = new GraphProto { Name = "region" };
        int opset = 18;
        for (int i = 0; i < region.InputCount; i++) graph.Input.Add(Port(i, region.Values[i]));
        foreach (int id in region.Outputs) graph.Output.Add(Port(id, region.Values[id]));
        for (int i = 0; i < region.Steps.Length; i++)
        {
            cancellation.ThrowIfCancellationRequested();
            var step = region.Steps[i];
            opset = Math.Max(opset, ModernOpset(step.Operation));
            var node = new NodeProto { OpType = step.Operation.Kind.ToString(), Name = $"step_{i}" };
            foreach (int input in step.Inputs) node.Input.Add(Name(input));
            node.Output.Add(Name(region.InputCount + i));
            switch (step.Operation)
            {
                case DataSelection selection:
                    i = LowerSelection(graph, node, region, i, selection);
                    continue;
                case TemporalConvolution or ProductGradient or ConvolutionGradient:
                    LowerProductProjection(graph, node, step.Operation, [..step.Inputs.Select(s => region.Values[s])]);
                    continue;
                case RandomSample sample:
                    LowerSample(graph, node, sample);
                    continue;
                case ControlFlow control:
                    opset = Math.Max(opset, LowerControl(graph, node, control, cancellation, directMl));
                    continue;
                case CovarianceMatrix covariance:
                    LowerCovariance(graph, node, covariance, region.Values[step.Inputs[0]].Dimensions.AsSpan());
                    continue;
                case FiniteDifference finiteDifference:
                    LowerDerivative(graph, node, finiteDifference, region.Values[step.Inputs[0]], cancellation);
                    continue;
                case SampledAxis sampled:
                    LowerSampledAxis(graph, node, sampled);
                    continue;
                case SignalWindow window:
                    LowerSignalWindow(graph, node, window);
                    continue;
                case MelFilterBank filterBank:
                    LowerMel(graph, node, filterBank);
                    continue;
                case TopDetection:
                    LowerDetection(graph, node, region.Values[step.Inputs[1]]);
                    continue;
                case CacheUpdate cacheUpdate:
                {
                    var past = region.Values[step.Inputs[0]].Dimensions;
                    var writes = region.Values[step.Inputs[1]].Dimensions;
                    var cacheNodes = new List<NodeProto>();
                    CacheExpression.Emit(node, cacheUpdate, past.Length, past[cacheUpdate.Axis],
                        writes[cacheUpdate.Axis], new RegionNames(node.Name), cacheNodes);
                    graph.Node.AddRange(cacheNodes);
                    continue;
                }
                case SpectralTransform spectrum:
                    opset = Math.Max(opset, 20);
                    LowerSpectrum(graph, node, spectrum, region.Values[step.Inputs[0]], directMl);
                    continue;
                case TensorLiteral or ArithmeticRange or DenseFill or AxisRange or IdentityMatrix or CategoryIndicator:
                    LowerFactory(graph, node, step.Operation, region.Values[region.InputCount + i]);
                    continue;
                case RecurrentLayer recurrent:
                    bool expand = expandRecurrent || directMl && !RecurrentPlan.NativeSequence(region, i, recurrent);
                    i = LowerRecurrent(graph, region, i, recurrent, expand, cancellation);
                    continue;
                case CumulativeExtremum prefixScan:
                {
                    bool pairedScan = region.SharesPrefix(i + 1);
                    var scanLayout = new PrefixLayout(prefixScan, region.Values[step.Inputs[0]], pairedScan);
                    string? positions = prefixScan.Indices ? node.Output[0] : pairedScan ? Name(region.InputCount + i + 1) : null;
                    LowerPrefix(graph, node, scanLayout, prefixScan, prefixScan.Indices ? null : node.Output[0], positions, cancellation);
                    if (pairedScan) ++i;
                    continue;
                }
                case EmbeddingBagAdjoint reverseBag:
                    LowerEmbeddingBagGradient(graph, node, reverseBag, region.Values[region.InputCount + i]);
                    continue;
                case EmbeddingBag bag:
                {
                    var bagLayout = new EmbeddingBagLayout(bag, region.Values[step.Inputs[0]],
                        region.Values[step.Inputs[1]], region.Values[step.Inputs[2]]);
                    var targetBags = new string?[4];
                    targetBags[bag.Projection] = node.Output[0];
                    while (region.SharesBag(i + 1))
                    {
                        ++i;
                        var nextBag = (EmbeddingBag)region.Steps[i].Operation;
                        targetBags[nextBag.Projection] = Name(region.InputCount + i);
                    }
                    LowerEmbeddingBag(graph, node, bag, bagLayout, targetBags);
                    continue;
                }
                case OrderStatistic order:
                {
                    bool pairedOrder = region.SharesOrder(i + 1);
                    var ordering = new OrderStatisticLayout(order, region.Values[step.Inputs[0]]);
                    string? indexPort = order.Indices ? node.Output[0] : pairedOrder ? Name(region.InputCount + i + 1) : null;
                    LowerOrderStatistic(graph, node, order, ordering, order.Indices ? null : node.Output[0], indexPort);
                    if (pairedOrder) ++i;
                    continue;
                }
                case TensorQuantile quantile:
                    LowerQuantile(graph, node, quantile,
                        new QuantileLayout(quantile, region.Values[step.Inputs[0]], region.Values[step.Inputs[1]]));
                    continue;
                case MaxUnpooling unpool:
                {
                    var placement = new UnpoolLayout(unpool, region.Values[step.Inputs[0]], region.Values[step.Inputs[1]]);
                    LowerWindowScatter(graph, node, placement.Rows, placement.Entries, placement.Columns, placement.Output,
                        accumulate: false);
                    continue;
                }
                case IndexedPoolAdjoint poolGradient:
                    LowerIndexedPoolGradient(graph, node, new(poolGradient, region.Values[step.Inputs[0]],
                        region.Values[step.Inputs[1]], step.Inputs.Length == 3 ? region.Values[step.Inputs[2]] : null), cancellation);
                    continue;
                case FractionalPooling fractions:
                {
                    bool pairedFractions = region.SharesIndexedPool(i + 1);
                    var fractionInput = region.Values[step.Inputs[0]];
                    var counts = new FractionalPoolLayout(fractions, fractionInput, region.Values[step.Inputs[1]], pairedFractions);
                    string? positions = fractions.Indices ? node.Output[0] : pairedFractions ? Name(region.InputCount + i + 1) : null;
                    LowerFractionalPool(graph, node, fractionInput, counts, fractions.Indices ? null : node.Output[0],
                        positions, cancellation);
                    if (pairedFractions) ++i;
                    continue;
                }
                case IndexedPooling picked:
                {
                    bool pairedPool = region.SharesIndexedPool(i + 1);
                    var poolLayout = new IndexedPoolLayout(picked, region.Values[step.Inputs[0]], pairedPool);
                    string? indexPort = picked.Indices ? node.Output[0] : pairedPool ? Name(region.InputCount + i + 1) : null;
                    LowerIndexedPool(graph, node, poolLayout, picked.Indices ? null : node.Output[0], indexPort, cancellation);
                    if (pairedPool) ++i;
                    continue;
                }
                case ActivatedProduct activated:
                {
                    if (activated.UseGelu) opset = Math.Max(opset, 20);
                    var names = new RegionNames(node.Name);
                    var layers = new List<NodeProto>();
                    var expr = new OnnxExpression(node.Domain, names, layers);
                    string matrix = expr.Call("Gemm", [.. node.Input], Float("alpha", activated.Product.Alpha),
                        Float("beta", activated.Product.Beta));
                    expr.Assign(node.Output[0], activated.UseGelu ? "Gelu" : "Relu", [matrix]);
                    graph.Node.AddRange(layers);
                    continue;
                }
                case ColumnNorm or SliceRenorm:
                    LowerMatrixNorm(graph, node, step.Operation, region.Values[step.Inputs[0]]);
                    continue;
                case PowerBasis basis:
                    LowerBasis(graph, node, basis, region.Values[step.Inputs[0]]);
                    continue;
                case DenseContraction product:
                    LowerContraction(graph, node, product, step.Inputs.Select(s => region.Values[s]).ToArray());
                    continue;
                case MatrixPower power:
                    LowerMatrixPower(graph, node, power, region.Values[step.Inputs[0]]);
                    continue;
                case SliceUpdate update:
                    LowerSliceUpdate(graph, node, update, new(update, step.Inputs.Select(s => region.Values[s]).ToArray()));
                    continue;
                case SequencePadding sequences:
                    LowerSequencePadding(graph, node, sequences, step.Inputs.Select(s => region.Values[s]).ToArray());
                    continue;
                case TransformerEncoder encoder:
                    LowerEncoder(graph, node, encoder, new(encoder, step.Inputs.Select(s => region.Values[s]).ToArray()));
                    continue;
                case ProjectedSelfAttention self:
                    var selfLayout = new SelfAttentionLayout(self,
                        step.Inputs.Select(s => region.Values[s]).ToArray());
                    bool paired = region.SharesSelfAttention(i + 1);
                    LowerSelfAttention(graph, node, self, selfLayout,
                        paired ? Name(region.InputCount + i + 1) : self.ReturnWeights ? node.Output[0] : null);
                    if (paired) ++i;
                    continue;
                case PackedAttentionProjection:
                    var qkvOutput = region.Values[region.InputCount + i];
                    LowerAttentionProjection(graph, node, qkvOutput, OrderedOutputs(region, ref i));
                    continue;
                case LayerNormAdjoint normGradient:
                    LowerLayerAdjoint(graph, node, normGradient, region.Values[step.Inputs[0]].Dimensions.Length,
                        OrderedOutputs(region, ref i));
                    continue;
                case VectorMetric metric:
                    LowerMetric(graph, node, metric, new(metric, step.Inputs.Select(s => region.Values[s]).ToArray()),
                        region.Values[step.Inputs[metric.Reverse ? 1 : 0]], cancellation);
                    continue;
                case WeightScaling scaling:
                    LowerWeightScaling(graph, node, scaling, region.Values[step.Inputs[0]].Dimensions.Length,
                        OrderedOutputs(region, ref i));
                    continue;
                case SortedInsertion insertion:
                    LowerInsertion(graph, node, insertion,
                        new InsertionLayout(region.Values[step.Inputs[0]], region.Values[step.Inputs[1]]));
                    continue;
                case SetMembership membership:
                    LowerMembership(graph, node, membership, region.Values[step.Inputs[0]]);
                    continue;
                case TensorRoll or QuarterTurn or AxisOperation { Kind: OperationKind.Stack }:
                case MeshCoordinate or SequenceAssembly or ChunkConcatenation or FlatSection or CombinationRows:
                    LowerArrangement(graph, node, step.Operation, [.. step.Inputs.Select(s => region.Values[s])], cancellation);
                    continue;
                case GridAdjoint spatialGradient:
                    LowerGridAdjoint(graph, node, spatialGradient, [.. step.Inputs.Select(s => region.Values[s])]);
                    continue;
                case AffineGrid transform:
                    opset = Math.Max(opset, 20);
                    LowerAffineGrid(graph, node, transform);
                    break;
                case RoiPooling roi:
                    LowerRoi(node, roi);
                    break;
                case GridSampling gridSample:
                    opset = Math.Max(opset, 20);
                    LowerGrid(graph, node, gridSample);
                    break;
                case DeformableConvolution deformation:
                    opset = Math.Max(opset, 20);
                    LowerDeformable(graph, node, deformation, region.Values[step.Inputs[0]],
                        region.Values[step.Inputs[1]], region.Values[region.InputCount + i]);
                    continue;
                case ImageColumns patches:
                    LowerColumns(graph, node, patches, new(patches, region.Values[step.Inputs[0]]), cancellation);
                    break;
                case PaddingGradient reversePadding:
                    LowerPaddingGradient(graph, node, new(reversePadding, region.Values[step.Inputs[0]],
                        region.Values[step.Inputs[1]]), cancellation);
                    break;
                case SlidingWindow sliding:
                    LowerWindow(graph, node, sliding, new(sliding, region.Values[step.Inputs[0]]), cancellation);
                    break;
                case MatrixDiagonal projection:
                    LowerDiagonal(graph, node, projection, new(projection, step.Inputs.Select(id => region.Values[id]).ToArray()));
                    continue;
                case InactiveDropout:
                    node.OpType = "Identity";
                    break;
                case GatedLinearUnit gate:
                    LowerGate(graph, node, gate, region.Values[step.Inputs[gate.SampleIndex]]);
                    break;
                case ClassIndexLoss classification:
                    LowerClassification(graph, node, classification);
                    break;
                case SampleLoss objective:
                    LowerSampleLoss(graph, node, objective, region.Values[step.Inputs[^1]].Bytes / sizeof(float));
                    continue;
                case RegressionLoss loss:
                    LowerLoss(graph, node, loss, region.Values[step.Inputs[^1]].Bytes / sizeof(float));
                    break;
                case ActivationGradient:
                case TensorOperation { Kind: OperationKind.LogSigmoidBuffer or OperationKind.PReluGradient or OperationKind.PReluSlopeGradient }:
                case ValueThreshold or NonFiniteReplacement:
                case TensorOperation { Kind: OperationKind.AddRelu or OperationKind.TensorClamp }:
                case TensorOperation { Kind: OperationKind.Asin or OperationKind.Atan or OperationKind.Asinh } when directMl:
                case OrthogonalPolynomial:
                case { Kind: >= OperationKind.Rsqrt and <= OperationKind.XLog1PY or
                    OperationKind.BesselK0 or OperationKind.BesselK1 or OperationKind.ScaledBesselK0 or OperationKind.ScaledBesselK1 or
                    OperationKind.BesselI0 or OperationKind.BesselI1 or OperationKind.ScaledBesselI0 or OperationKind.ScaledBesselI1 or
                    OperationKind.InverseErf or OperationKind.NormalQuantile or OperationKind.Entropy or
                    OperationKind.Erfc or OperationKind.Erfcx or OperationKind.NormalCdf or OperationKind.LogNormalCdf or
                    >= OperationKind.LogAddExp and <= OperationKind.FMax or
                    OperationKind.Remainder or OperationKind.FloorDivide or OperationKind.TruncateDivide }:
                    PointwiseModel.Lower(graph, node, step.Operation);
                    break;
                case TensorOperation { Kind: OperationKind.ExpandLike }:
                    // Copy only the shape of the destination. An arithmetic expression
                    // involving its contents would propagate NaNs and signed zeros.
                    string extent = $"extent_{i}";
                    graph.Node.Add(new NodeProto { OpType = "Shape", Name = extent,
                        Input = { node.Input[0] }, Output = { extent } });
                    node.OpType = "Expand";
                    node.Input[0] = node.Input[1];
                    node.Input[1] = extent;
                    break;
                case TensorOperation { Kind: OperationKind.Where } when region.Values[step.Inputs[1]].Type == ScalarType.Bool:
                    // The pinned CPU provider has no Where(bool, bool, bool) kernel.
                    // Keep the original three-way broadcast and value name for all consumers.
                    string not = $"not_{i}", yes = $"yes_{i}", no = $"no_{i}";
                    graph.Node.Add(new NodeProto { Name = not, OpType = "Not", Input = { node.Input[0] }, Output = { not } });
                    graph.Node.Add(new NodeProto { Name = yes, OpType = "And", Input = { node.Input[0], node.Input[1] }, Output = { yes } });
                    graph.Node.Add(new NodeProto { Name = no, OpType = "And", Input = { not, node.Input[2] }, Output = { no } });
                    node.OpType = "Or";
                    node.Input.Clear();
                    node.Input.Add(yes);
                    node.Input.Add(no);
                    break;
                case TensorOperation { Kind: OperationKind.MatMul }:
                    LowerVectorProduct(graph, node, region.Values[step.Inputs[0]].Dimensions.Length,
                        region.Values[step.Inputs[1]].Dimensions.Length);
                    break;
                case AffineProduct product:
                    LowerProduct(graph, node, product);
                    break;
                case Gemm gemm:
                    node.Attribute.Add(Integer("transA", gemm.TransposeLeft ? 1 : 0));
                    node.Attribute.Add(Integer("transB", gemm.TransposeRight ? 1 : 0));
                    node.Attribute.Add(Float("alpha", gemm.Alpha));
                    node.Attribute.Add(Float("beta", gemm.Beta));
                    break;
                case Normalization norm:
                    if (!norm.HasScale)
                    {
                        // ONNX requires Scale. Generate its bounded shape in the graph
                        // without sending a synthetic weight through the FX boundary.
                        var scaleShape = RegionShapes.UnitScale(norm, region.Values[step.Inputs[0]]);
                        string scaleId = node.Name + "_unit_scale";
                        var constant = new NodeProto { Name = scaleId, Output = { scaleId } };
                        LowerFactory(graph, constant, new DenseFill(scaleShape.Dimensions.AsSpan(), 1f), scaleShape);
                        node.Input.Add(scaleId);
                    }
                    if (norm.Kind == OperationKind.RMSNormalization &&
                        (norm.Projection > 0 || region.SharesNormalization(i + 1)))
                    {
                        LowerRmsStatistics(graph, node, norm, region.Values[step.Inputs[0]].Dimensions.Length,
                            OrderedOutputs(region, ref i));
                        continue;
                    }
                    if (norm.Kind != OperationKind.BatchNormalization) node.Attribute.Add(Integer("axis", norm.Axis));
                    node.Attribute.Add(Float("epsilon", norm.Epsilon));
                    if (norm.Kind == OperationKind.LayerNormalization)
                    {
                        node.Output.Clear();
                        while (true)
                        {
                            int normProjection = ((Normalization)region.Steps[i].Operation).Projection;
                            while (node.Output.Count < normProjection)
                                node.Output.Add(node.Name + "_private_" + node.Output.Count);
                            node.Output.Add(Name(region.InputCount + i));
                            if (!region.SharesNormalization(i + 1)) break;
                            ++i;
                        }
                    }
                    break;
                case BatchStage batchStage:
                    LowerBatchStage(graph, node, batchStage, region.Values[step.Inputs[0]],
                        OrderedOutputs(region, ref i, batchStage.Ports));
                    continue;
                case BatchStatistics batch:
                    if (batch.Backward)
                        LowerBatchAdjoint(graph, node, region.Values[step.Inputs[0]], OrderedOutputs(region, ref i));
                    else
                        GroupNormalizationModel.Lower(graph, node, region.Values[step.Inputs[0]], null, batch.Epsilon,
                            OrderedOutputs(region, ref i, batch.Momentum.HasValue ? 5 : 3), batch.Momentum);
                    continue;
                case ChannelNormalization { Groups: long groups } channels:
                    GroupNormalizationModel.Lower(graph, node, region.Values[step.Inputs[0]], groups, channels.Epsilon,
                        OrderedOutputs(region, ref i));
                    continue;
                case GroupNormAdjoint groupGradient:
                    LowerGroupAdjoint(graph, node, groupGradient, region.Values[step.Inputs[0]],
                        OrderedOutputs(region, ref i));
                    continue;
                case ChannelNormalization instance:
                    node.Attribute.Add(Float("epsilon", instance.Epsilon));
                    break;
                case RotaryEmbedding rotation:
                    LowerRotary(graph, node, rotation, step.Inputs.Select(id => region.Values[id]).ToArray());
                    continue;
                case ConvolutionCombination combinedWindow:
                    LowerCombination(graph, node, combinedWindow);
                    continue;
                case GradientScale scaleStage:
                    LowerScale(graph, node, scaleStage);
                    continue;
                case OptimizerProjection optimizer:
                    LowerOptimizer(graph, node, optimizer, OrderedOutputs(region, ref i, optimizer.Ports));
                    continue;
                case RecurrentAdjoint sequenceAdjoint:
                    var adjointLayout = new RecurrentAdjointLayout(sequenceAdjoint,
                        [.. step.Inputs.Select(s => region.Values[s])]);
                    LowerRecurrentAdjoint(graph,node,adjointLayout.Geometry,
                        OrderedOutputs(region,ref i,RecurrentAdjoint.Ports));
                    continue;
                case RecurrentCellStep cellStep:
                    var cellLayout = new RecurrentCellLayout(cellStep, [.. step.Inputs.Select(s => region.Values[s])]);
                    LowerCell(graph, node, cellStep, cellLayout.Width, OrderedOutputs(region, ref i, cellStep.Ports));
                    continue;
                case AttentionResult trainingAttention:
                    var trainingLayout = new AttentionResultLayout(trainingAttention,
                        [.. step.Inputs.Select(s => region.Values[s])]);
                    LowerAttentionResults(graph, node, trainingAttention, trainingLayout.Geometry,
                        OrderedOutputs(region, ref i, trainingAttention.Ports));
                    continue;
                case Attention attention:
                    bool pairedAttention = region.IsPairedAttention(i + 1);
                    LowerAttention(graph, node, attention, step.Inputs.Select(id => region.Values[id]).ToArray(),
                        pairedAttention ? Name(region.InputCount + i + 1) : null);
                    if (pairedAttention) i++;
                    continue;
                case TensorExtent dimensionsOf:
                    if (dimensionsOf.Kind == OperationKind.Shape)
                    {
                        int rank = region.Values[step.Inputs[0]].Dimensions.Length;
                        var (start, length) = dimensionsOf.Slice(rank);
                        if (start != 0) node.Attribute.Add(Integer("start", start));
                        if (start + length != rank) node.Attribute.Add(Integer("end", start + length));
                    }
                    break;
                case SequenceReversal reverse:
                    if (directMl)
                    {
                        LowerReversal(graph, node, reverse, region.Values[step.Inputs[0]].Dimensions.AsSpan(),
                            new RegionNames(node.Name), cancellation);
                        continue;
                    }
                    var preparation = new List<NodeProto>();
                    var expression = new OnnxExpression(node.Domain, new RegionNames(node.Name), preparation);
                    node.Input[1] = expression.ReversalLengths(node.Input[1]);
                    graph.Node.AddRange(preparation);
                    node.Attribute.Add(Integer("batch_axis", reverse.BatchAxis));
                    node.Attribute.Add(Integer("time_axis", reverse.TimeAxis));
                    break;
                case GatherOperation gather:
                    node.Attribute.Add(Integer("axis", gather.Axis));
                    break;
                case IndexedOperation index:
                    if (index.CoordinateColumns > 0) PackCoordinates(graph, node, index.CoordinateColumns);
                    if (index.AxisVector || index.ScalarUpdate)
                        ExpandScatter(graph, node, index, region.Values[step.Inputs[0]], region.Values[step.Inputs[1]]);
                    if (index.BatchDimensions != 0) node.Attribute.Add(Integer("batch_dims", index.BatchDimensions));
                    if (index.Axis != 0) node.Attribute.Add(Integer("axis", index.Axis));
                    if (index.Reduction != ScatterReduction.None)
                        node.Attribute.Add(new AttributeProto { Name = "reduction", Type = AttributeKind.String,
                            S = ByteString.CopyFromUtf8(index.Reduction.ToString().ToLowerInvariant()) });
                    break;
                case SliceOperation slice:
                    foreach (var values in new[] { slice.Starts, slice.Ends, slice.Axes, slice.Steps })
                    {
                        var parameter = new TensorProto
                        {
                            Name = $"slice_{i}_{node.Input.Count}", DataType = (int)ScalarType.Int64,
                            Dims = { values.Length }
                        };
                        parameter.Int64Data.AddRange(values);
                        graph.Initializer.Add(parameter);
                        node.Input.Add(parameter.Name);
                    }
                    if (slice.RemoveAxis)
                    {
                        string result = node.Output[0], axis = node.Input[3];
                        node.Output[0] = $"slice_{i}_one";
                        graph.Node.Add(node);
                        node = new NodeProto { OpType = "Squeeze", Name = $"select_{i}",
                            Input = { node.Output[0], axis }, Output = { result } };
                    }
                    break;
                case ChannelRearrangement rearrangement:
                    ChannelPermutationModel.Lower(graph, node, rearrangement, region.Values[step.Inputs[0]],
                        region.Values[region.InputCount + i]);
                    break;
                case SignedInfinity infinity:
                    node.Attribute.Add(Integer(infinity.Positive ? "detect_negative" : "detect_positive", 0));
                    break;
                case TensorOperation { Kind: OperationKind.IsFinite }:
                    string nan = $"nan_{i}", inf = $"inf_{i}", invalid = $"invalid_{i}";
                    graph.Node.Add(new NodeProto { Name = nan, OpType = "IsNaN", Input = { node.Input[0] }, Output = { nan } });
                    graph.Node.Add(new NodeProto { Name = inf, OpType = "IsInf", Input = { node.Input[0] }, Output = { inf } });
                    graph.Node.Add(new NodeProto { Name = invalid, OpType = "Or", Input = { nan, inf }, Output = { invalid } });
                    node.OpType = "Not";
                    node.Input[0] = invalid;
                    break;
                case TensorOperation { Kind: OperationKind.NotEqual }:
                    NegateEquality(graph, node);
                    break;
                case NumericMask mask:
                    string predicate = $"predicate_{i}";
                    var comparison = new NodeProto
                    {
                        Name = predicate, OpType = mask.Predicate.ToString(), Input = { node.Input }, Output = { predicate }
                    };
                    if (mask.Predicate == OperationKind.NotEqual) NegateEquality(graph, comparison);
                    graph.Node.Add(comparison);
                    node.OpType = "Cast";
                    node.Input.Clear();
                    node.Input.Add(predicate);
                    node.Attribute.Add(Integer("to", (int)ScalarType.Float32));
                    break;
                case ResizeAdjoint backwardResize:
                    LowerSampling(graph, node, backwardResize.Forward, backwardResize, cancellation);
                    break;
                case FilteredResize forwardResize:
                    LowerSampling(graph, node, forwardResize, null, cancellation);
                    break;
                case LinearResize linear:
                    var sizes = new TensorProto
                    {
                        Name = $"resize_{i}", DataType = (int)ScalarType.Int64, Dims = { linear.Rank },
                        Int64Data = { region.Values[region.InputCount + i].Dimensions }
                    };
                    graph.Initializer.Add(sizes);
                    node.Input.Add("");
                    node.Input.Add("");
                    node.Input.Add(sizes.Name);
                    node.Attribute.Add(new AttributeProto { Name = "mode", Type = AttributeKind.String,
                        S = ByteString.CopyFromUtf8("linear") });
                    node.Attribute.Add(new AttributeProto { Name = "coordinate_transformation_mode", Type = AttributeKind.String,
                        S = ByteString.CopyFromUtf8(linear.Sampling == ResizeSampling.LinearAligned ? "align_corners" : "half_pixel") });
                    break;
                case NearestResize resize:
                    var scales = new TensorProto
                    {
                        Name = $"resize_{i}", DataType = (int)ScalarType.Float32, Dims = { resize.Rank }
                    };
                    var source = region.Values[step.Inputs[0]].Dimensions;
                    var destination = region.Values[region.InputCount + i].Dimensions;
                    for (int iAxis = 0; iAxis < resize.Rank; ++iAxis)
                        scales.FloatData.Add(destination[iAxis] / source[iAxis]);
                    graph.Initializer.Add(scales);
                    node.Input.Add("");
                    node.Input.Add(scales.Name);
                    node.Attribute.Add(new AttributeProto { Name = "coordinate_transformation_mode", Type = AttributeKind.String,
                        S = ByteString.CopyFromUtf8("asymmetric") });
                    node.Attribute.Add(new AttributeProto { Name = "nearest_mode", Type = AttributeKind.String,
                        S = ByteString.CopyFromUtf8("floor") });
                    break;
                case TensorPadding padding:
                    if (directMl && padding.Crops)
                    {
                        LowerCropping(graph, node, padding, region.Values[step.Inputs[0]].Dimensions.AsSpan(),
                            opset, new RegionNames(node.Name));
                        continue;
                    }
                    if (padding.Mode == BorderMode.Wrap) opset = Math.Max(opset, 19);
                    var pads = new TensorProto
                    {
                        Name = $"pad_{i}", DataType = (int)ScalarType.Int64, Dims = { padding.Pads.Length },
                        Int64Data = { padding.Pads }
                    };
                    graph.Initializer.Add(pads);
                    node.Input.Add(pads.Name);
                    if (padding.Mode == BorderMode.Constant)
                    {
                        var value = new TensorProto
                        {
                            Name = $"border_{i}", DataType = (int)ScalarType.Float32, FloatData = { padding.Value }
                        };
                        graph.Initializer.Add(value);
                        node.Input.Add(value.Name);
                    }
                    else
                        node.Attribute.Add(new AttributeProto { Name = "mode", Type = AttributeKind.String,
                            S = ByteString.CopyFromUtf8(padding.Mode.ToString().ToLowerInvariant()) });
                    break;
                case EinsteinSum axisProduct when axisProduct.Equation.ProductAxes() is { } productAxes:
                    LowerBroadcastProduct(graph, node, productAxes.Left, productAxes.Right, productAxes.Output);
                    break;
                case EinsteinSum contraction:
                    node.Attribute.Add(new AttributeProto { Name = "equation", Type = AttributeKind.String,
                        S = ByteString.CopyFromUtf8(contraction.Equation.Expression) });
                    break;
                case DynamicQuantization:
                {
                    string[] ports = [node.Name + "_quantized", node.Name + "_scale", node.Name + "_zero"];
                    do
                    {
                        var projection = (DynamicQuantization)region.Steps[i].Operation;
                        ports[(int)projection.Output] = Name(region.InputCount + i);
                        if (!region.SharesQuantization(i + 1)) break;
                        ++i;
                    } while (true);
                    node.Output.Clear();
                    node.Output.Add(ports);
                    break;
                }
                case LinearQuantization quantization:
                    LowerQuantization(node, quantization, region.Values[step.Inputs[0]], region.Values[step.Inputs[1]], ref opset);
                    break;
                case FakeQuantization or QuantizationGradient:
                    LowerTrainingQuantization(graph, node, step.Operation);
                    continue;
                case Triangle triangle:
                    var diagonal = new TensorProto
                    {
                        Name = node.Name + "_diagonal", DataType = (int)ScalarType.Int64,
                        Int64Data = { triangle.EffectiveOffset(region.Values[step.Inputs[0]].Dimensions.AsSpan()) }
                    };
                    graph.Initializer.Add(diagonal);
                    node.Input.Add(diagonal.Name);
                    node.Attribute.Add(Integer("upper", triangle.Upper ? 1 : 0));
                    break;
                case CumulativeSum scan:
                    LowerSum(graph, node, scan);
                    break;
                case CumulativeProduct productScan:
                    LowerProduct(graph, node, productScan, region.Values[step.Inputs[0]], cancellation);
                    break;
                case TensorTiling tile:
                    LowerTiling(graph, node, tile, region.Values[step.Inputs[0]].Dimensions.AsSpan(),
                        region.Values[region.InputCount + i].Dimensions.AsSpan());
                    break;
                case ShapeTransform transform:
                    if (transform.Kind != OperationKind.Squeeze || !transform.Parameters.IsEmpty)
                    {
                        var parameter = new TensorProto
                        {
                            Name = $"shape_{i}", DataType = (int)ScalarType.Int64, Dims = { transform.Parameters.Length }
                        };
                        parameter.Int64Data.AddRange(transform.Parameters);
                        graph.Initializer.Add(parameter);
                        node.Input.Add(parameter.Name);
                    }
                    break;
                case Gelu gelu:
                    opset = Math.Max(opset, 20);
                    node.Attribute.Add(new AttributeProto { Name = "approximate", Type = AttributeKind.String,
                        S = ByteString.CopyFromUtf8(gelu.Approximate ? "tanh" : "none") });
                    break;
                case Swish swish:
                    node.Attribute.Add(Float("alpha", swish.Alpha));
                    break;
                case Clip { Bounds: { } limits }:
                    foreach (float bound in new[] { limits.Lower, limits.Upper })
                    {
                        var parameter = new TensorProto
                        {
                            Name = $"{node.Name}_bound_{node.Input.Count}", DataType = (int)ScalarType.Float32,
                            FloatData = { bound }
                        };
                        graph.Initializer.Add(parameter);
                        node.Input.Add(parameter.Name);
                    }
                    break;
                case Clip { Minimum: false, Maximum: true }:
                    node.Input.Insert(1, "");
                    break;
                case Clip:
                    break;
                case LocalResponseNormalization response:
                    node.Attribute.Add(Integer("size", response.Size));
                    node.Attribute.Add(Float("alpha", response.Alpha));
                    node.Attribute.Add(Float("beta", response.Beta));
                    node.Attribute.Add(Float("bias", response.Bias));
                    break;
                case LpNormalization or MeanVarianceNormalization or GlobalLpPooling:
                {
                    var normalization = new List<NodeProto>();
                    var identifiers = new RegionNames(node.Name);
                    if (step.Operation is LpNormalization normLp)
                        SpatialNormalizationModel.Normalize(node, ScalarType.Float32, identifiers, normalization, opset, normLp);
                    else if (step.Operation is MeanVarianceNormalization centered)
                        SpatialNormalizationModel.Center(node, identifiers, normalization, opset, centered);
                    else
                        SpatialNormalizationModel.Global(node, identifiers, normalization,
                            region.Values[step.Inputs[0]].Dimensions.Length, ((GlobalLpPooling)step.Operation).Order);
                    graph.Node.AddRange(normalization);
                    continue;
                }
                case GatherAdjoint lookup:
                    LowerGatherGradient(graph, node, lookup, region.Values[step.Inputs[0]],
                        region.Values[step.Inputs[lookup.Indices]], region.Values[region.InputCount + i]);
                    break;
                case AveragePoolAdjoint averageGradient:
                    LowerAverageGradient(graph, node, new(averageGradient, region.Values[step.Inputs[0]],
                        region.Values[step.Inputs[1]]), cancellation);
                    break;
                case SpatialPooling pool:
                    node.Attribute.Add(Vector("kernel_shape", pool.Axes.Select(a => a.Kernel)));
                    node.Attribute.Add(Vector("strides", pool.Axes.Select(a => a.Stride)));
                    node.Attribute.Add(Vector("pads", pool.Axes.Select(a => a.Before).Concat(pool.Axes.Select(a => a.After))));
                    if (pool.Axes.Any(a => a.Dilation != 1))
                    {
                        if (pool.Kind == OperationKind.AveragePool) opset = Math.Max(opset, 19);
                        node.Attribute.Add(Vector("dilations", pool.Axes.Select(a => a.Dilation)));
                    }
                    if (pool is Pooling { Kind: OperationKind.AveragePool } average)
                        node.Attribute.Add(Integer("count_include_pad", average.IncludePad ? 1 : 0));
                    if (pool is LpPooling lp) node.Attribute.Add(Integer("p", lp.Order));
                    break;
                case TensorOperation when step.Operation.Kind == OperationKind.Mod:
                    node.Attribute.Add(Integer("fmod", 1));
                    break;
                case BitTransform { Kind: OperationKind.BitShift } bit:
                    LowerShift(graph, node, bit);
                    continue;
                case BitTransform:
                case TensorOperation:
                    break;
                case ActivationOperation activation:
                    var (first, second) = OnnxOperations.Coefficients(activation.Kind);
                    if (activation.Alpha is { } alpha)
                        node.Attribute.Add(new AttributeProto { Name = first, Type = AttributeKind.Float, F = alpha });
                    if (activation.Beta is { } beta)
                        node.Attribute.Add(new AttributeProto { Name = second, Type = AttributeKind.Float, F = beta });
                    break;
                case MaskedNormalization masked:
                    LowerMaskedSoftmax(graph, node, masked);
                    break;
                case AxisOperation { IsSoftmaxGradient: true } derivative:
                    LowerSoftmaxGradient(graph, node, derivative);
                    break;
                case AxisOperation axis:
                    node.Attribute.Add(Integer("axis", axis.Axis));
                    break;
                case Transpose transpose:
                    node.Attribute.Add(Vector("perm", transpose.Permutation));
                    break;
                case TensorBitCast reinterpret:
                    // Complex/double region ports use packed lanes. Exporting them as a scalar
                    // BitCast would silently change the width or shape on the wire.
                    if (region.Values[step.Inputs[0]].Type is ScalarType.Complex64 or ScalarType.Float64 ||
                        reinterpret.Target is ScalarType.Complex64 or ScalarType.Float64)
                        throw new NotSupportedException("Packed tensor views require the managed CPU path.");
                    node.Attribute.Add(Integer("to", (int)reinterpret.Target));
                    break;
                case TensorConversion conversion:
                    // The second CastLike input supplies only the result type. Resolve it
                    // before device selection so providers need only implement Cast.
                    var fromType = region.Values[step.Inputs[0]].Type;
                    var toType = region.Values[region.InputCount + i].Type;
                    if (toType == ScalarType.Bool && fromType is ScalarType.Float32 or ScalarType.Int64)
                    {
                        LowerBooleanCast(graph, node, fromType);
                        break;
                    }
                    node.OpType = "Cast";
                    node.Attribute.Add(Integer("to", (int)toType));
                    if (conversion.Target == null) node.Input.RemoveAt(1);
                    break;
                case RankedSelection selection:
                    string? pairedIndices = region.IsPairedIndex(i + 1) ? Name(region.InputCount + i + 1) : null;
                    LowerSelection(graph, node, selection, pairedIndices);
                    if (pairedIndices != null) i++;
                    continue;
                case ExtremumValue extremum:
                    string? pairedPosition = region.IsPairedExtremum(i + 1) ? Name(region.InputCount + i + 1) : null;
                    LowerExtremum(graph, node, extremum, region.Values[step.Inputs[0]].Dimensions.Length, pairedPosition);
                    if (pairedPosition != null) i++;
                    break;
                case IndexReduction indexReduction:
                    LowerIndex(graph, node, indexReduction, region.Values[step.Inputs[0]].Dimensions.Length);
                    break;
                case StatisticalReduction statistics:
                    string? pairedMean = region.IsPairedMean(i + 1) ? Name(region.InputCount + i + 1) : null;
                    LowerStatistics(graph, node, statistics, region.Values[step.Inputs[0]],
                        region.Values[region.InputCount + i], pairedMean);
                    if (pairedMean != null) i++;
                    break;
                case Reduction reduction:
                    node.Attribute.Add(Integer("keepdims", reduction.KeepDimensions ? 1 : 0));
                    if (!reduction.Axes.IsEmpty)
                    {
                        var axes = new TensorProto
                        {
                            Name = $"axes_{i}", DataType = (int)ScalarType.Int64, Dims = { reduction.Axes.Length }
                        };
                        axes.Int64Data.AddRange(reduction.Axes);
                        graph.Initializer.Add(axes);
                        node.Input.Add(axes.Name);
                    }
                    break;
                case QuantizedProduct product:
                    if (!product.LeftZero && product.RightZero) node.Input.Insert(2, string.Empty);
                    if (product.Window != null) AddConvolutionAttributes(node, product.Window);
                    break;
                case ConvolutionOperation conv:
                    AddConvolutionAttributes(node, conv);
                    break;
                default:
                    throw new NotSupportedException("Unsupported region operation.");
            }
            graph.Node.Add(node);
        }
        return new ModelProto
        {
            IrVersion = 9, OpsetImport = { new OperatorSetIdProto { Version = opset } }, Graph = graph
        };
    }

    private static void AddConvolutionAttributes(NodeProto node, ConvolutionOperation conv)
    {
        if (conv is TransposedConvolution inverse)
        {
            if (inverse.OutputPadding.Any(p => p != 0))
                node.Attribute.Add(Vector("output_padding", inverse.OutputPadding));
            if (!inverse.RequestedShape.IsEmpty)
                node.Attribute.Add(Vector("output_shape", inverse.RequestedShape));
        }
        node.Attribute.Add(Integer("group", conv.Groups));
        node.Attribute.Add(Vector("strides", conv.Axes.Select(a => a.Stride)));
        node.Attribute.Add(Vector("dilations", conv.Axes.Select(a => a.Dilation)));
        if (conv.Padding == PaddingMode.Explicit)
            node.Attribute.Add(Vector("pads", conv.Axes.Select(a => a.Before).Concat(conv.Axes.Select(a => a.After))));
        else
            node.Attribute.Add(new AttributeProto
            {
                Name = "auto_pad", Type = AttributeKind.String,
                S = ByteString.CopyFromUtf8(conv.Padding switch
                {
                    PaddingMode.Valid => "VALID", PaddingMode.SameUpper => "SAME_UPPER",
                    PaddingMode.SameLower => "SAME_LOWER", _ => throw new InvalidDataException()
                })
            });
    }

    private sealed class RegionNames(string prefix) : IOnnxNames
    {
        private int _ordinal;
        public string NewNode(string purpose) => $"{prefix}_{purpose}_{_ordinal++}";
    }

    private static string?[] OrderedOutputs(Region region, ref int index, int ports = 3)
    {
        var names = new string?[ports];
        while (true)
        {
            int port = region.Steps[index].Operation switch
            {
                LayerNormAdjoint gradient => gradient.Projection,
                Normalization norm => norm.Projection,
                ChannelNormalization normalization => normalization.Projection,
                BatchStage batchStage => batchStage.Projection,
                BatchStatistics batch => batch.Projection,
                GroupNormAdjoint groupGradient => groupGradient.Projection,
                WeightScaling scaling => scaling.Projection,
                PackedAttentionProjection qkv => qkv.Projection,
                AttentionResult result => result.Projection,
                OptimizerProjection optimizer => optimizer.Projection,
                RecurrentAdjoint sequenceAdjoint => sequenceAdjoint.Projection,
                RecurrentCellStep cellStep => cellStep.Projection,
                _ => throw new InvalidDataException("Invalid ordered projection.")
            };
            names[port] = Name(region.InputCount + index);
            if (!region.SharesOptimizer(index + 1) && !region.SharesRecurrentAdjoint(index + 1) &&
                !region.SharesNormalization(index + 1) && !region.SharesPackedAttention(index + 1) &&
                !region.SharesAttentionResult(index + 1) && !region.SharesCellStep(index + 1))
                return names;
            ++index;
        }
    }

    public static string Name(int id) => $"t{id}";

    private static void NegateEquality(GraphProto graph, NodeProto node)
    {
        string value = node.Name + "_equal";
        graph.Node.Add(new NodeProto { Name = value, OpType = "Equal", Input = { node.Input }, Output = { value } });
        node.OpType = "Not";
        node.Input.Clear();
        node.Input.Add(value);
    }

    private static AttributeProto Integer(string name, long value) =>
        new() { Name = name, Type = AttributeKind.Int, I = value };

    private static AttributeProto Float(string name, float value) =>
        new() { Name = name, Type = AttributeKind.Float, F = value };

    private static AttributeProto Label(string name, string value) =>
        new() { Name = name, Type = AttributeKind.String, S = ByteString.CopyFromUtf8(value) };

    private static AttributeProto Vector(string name, IEnumerable<long> items)
    {
        var result = new AttributeProto { Name = name, Type = AttributeKind.Ints };
        result.Ints.AddRange(items);
        return result;
    }

    private static ValueInfoProto Port(int id, TensorSpec spec)
    {
        var tensor = new TypeProto.Types.Tensor { ElemType = (int)spec.Type, Shape = new() };
        for (int i = 0; i < spec.Dimensions.Length; ++i)
            tensor.Shape.Dim.Add(i == spec.VariableAxis ? new TensorShapeProto.Types.Dimension() :
                new TensorShapeProto.Types.Dimension { DimValue = spec.Dimensions[i] });
        return new ValueInfoProto { Name = Name(id), Type = new TypeProto { TensorType = tensor } };
    }
}
