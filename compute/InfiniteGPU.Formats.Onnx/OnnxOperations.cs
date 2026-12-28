using InfiniteGPU.Compute.Operators;
using Onnx;
using AttributeKind = Onnx.AttributeProto.Types.AttributeType;

namespace InfiniteGPU.Formats.Onnx;

/// <summary>Normalize after ONNX schema validation. Keep unsupported attributes and incompatible revisions in ONNX.</summary>
public static partial class OnnxOperations
{
    public const int MinimumOpset = 7;

    /// <summary>Signatures reachable through this adapter. Each node still needs argument and shape validation.</summary>
    public static OperationKind? Kind(LibrarySchema schema)
    {
        if (schema is not { Domain: "", Since: int since, Deprecated: false } || schema.WritesState ||
            OperationNames.Onnx(schema.Domain, schema.Name) is not { } kind) return null;
        if (Earlier(schema))
            return ReferenceEquals(LibrarySchemas.Standard.Onnx(new("", schema.Name, since)), schema) ? kind : null;
        if (kind == OperationKind.InactiveDropout && since is not (7 or 10 or 12 or 13 or 22)) return null;
        // A revision can predate our earliest model opset and still be the active schema there.
        return ReferenceEquals(LibrarySchemas.Standard.Onnx(new("", schema.Name, Math.Max(MinimumOpset, since))), schema)
            ? kind : null;
    }

    private static SignalWindow? ReadWindow(NodeProto node, OperationKind kind, TensorProto? size)
    {
        if (node.Input is not [{ Length: > 0 }] || node.Output is not [{ Length: > 0 }] ||
            size == null || size.Name != node.Input[0] || size.Dims.Count != 0 ||
            !Accepts(node, "output_datatype", "periodic") ||
            Integer(node, "output_datatype", 1) != 1 || Integer(node, "periodic", 1) is not (0 or 1))
            return null;
        if (IndexVector(size, 1, scalar: true) is not [var extent] || extent is < 2 or > 16777216)
            return null;
        // The pinned ONNX HammingWindow-17 uses 25/46 and 21/46.
        bool periodic = Integer(node, "periodic", 1) != 0;
        return kind == OperationKind.HammingWindow
            ? new SignalWindow(kind, (int)extent, periodic, 25f / 46, 21f / 46)
            : new SignalWindow(kind, (int)extent, periodic);
    }

    private static Reduction? ReadReduction(NodeProto node, OperationKind kind, long opset,
        int inputRank, TensorProto? parameter)
    {
        if (inputRank is < 0 or > 32 || node.Output is not [{ Length: > 0 }] ||
            node.Input.Count == 0 || node.Input[0].Length == 0) return null;
        long keep = Integer(node, "keepdims", 1);
        if (keep is not (0 or 1)) return null;

        long[] axes;
        if (opset >= 18 || kind == OperationKind.ReduceSum && opset >= 13)
        {
            if (node.Input.Count > 2 || !Accepts(node, "keepdims", "noop_with_empty_axes")) return null;
            long empty = Integer(node, "noop_with_empty_axes", 0);
            if (empty is not (0 or 1)) return null;
            if (node.Input.Count == 2 && node.Input[1].Length > 0)
            {
                // A missing binding here is a dynamic input, not a request to reduce all axes.
                if (parameter == null || parameter.Name != node.Input[1] ||
                    parameter.DataType != (int)ScalarType.Int64 ||
                    IndexVector(parameter) is not { } frozen) return null;
                axes = frozen;
            }
            else
            {
                if (parameter != null || empty != 0) return null;
                axes = [];
            }
        }
        else
        {
            if (parameter != null || node.Input.Count != 1 || !Accepts(node, "axes", "keepdims")) return null;
            axes = Vector(node, "axes");
        }

        int used = 0;
        foreach (long axis in axes)
        {
            if (axis < -inputRank || axis >= inputRank || opset < 11 && axis < 0) return null;
            int bit = 1 << (int)(axis < 0 ? axis + inputRank : axis);
            if ((used & bit) != 0) return null;
            used |= bit;
        }
        return new Reduction(kind, axes, keep == 1);
    }

    public static PortableOperation? Normalize(NodeProto node, long opset, int inputRank,
        TensorProto? staticParameter = null, IReadOnlyList<TensorProto?>? sliceParameters = null,
        IReadOnlyList<TensorProto?>? padParameters = null, IReadOnlyList<TensorProto?>? resizeParameters = null,
        IReadOnlyList<TensorProto?>? columnParameters = null,
        ReadOnlySpan<long> inputShape = default, int output = 0, TensorProto? tileAxis = null,
        IReadOnlyList<TensorProto?>? sourceParameters = null)
    {
        if (sourceParameters != null && node.OpType is not ("Range" or "DFT" or "STFT" or "MelWeightMatrix" or
            "NonMaxSuppression")) return null;
        if (opset is > 0 and < MinimumOpset)
        {
            if (LibrarySchemas.Standard.Onnx(OperatorKey.Onnx(node.Domain, node.OpType, opset)) is not { } original)
                return null;
            if (ReferenceEquals(original, LibrarySchemas.Standard.Onnx(OperatorKey.Onnx(node.Domain, node.OpType, MinimumOpset))))
            {
                if (tileAxis != null) return null;
                return Normalize(node, MinimumOpset, inputRank, staticParameter, sliceParameters, padParameters,
                    resizeParameters, columnParameters, inputShape, output);
            }
            if (output != 0 && node.OpType != "Split" ||
                (staticParameter != null || tileAxis != null) && node.OpType != "Tile" ||
                sliceParameters != null || padParameters != null || resizeParameters != null || columnParameters != null ||
                Lift(node, original, "__shape", inputRank, staticParameter, tileAxis) is not { } lifted) return null;
            var canonical = Normalize(lifted.Node, MinimumOpset, inputRank, lifted.Shape,
                inputShape: inputShape, output: output);
            return lifted.EqualOperands && canonical is TensorOperation simple
                ? new TensorOperation(simple.Kind, requireEqualShapes: true) : canonical;
        }
        if (tileAxis != null || opset < MinimumOpset ||
            opset > LibrarySchemas.Standard.LatestStandardOpset ||
            OperationCatalog.Standard.Onnx(OperatorKey.Onnx(node.Domain, node.OpType, opset))?.Schema is not { } schema ||
            Kind(schema) is not { } kind) return null;
        // A control requires checked lexical captures and an analyzed body. Binding a
        // standalone node would lose the scope and the immutable trip-count proof.
        if (kind is OperationKind.If or OperationKind.Loop or OperationKind.Scan) return null;
        if (kind is OperationKind.NonZero or OperationKind.Unique or OperationKind.Compress ||
            kind == OperationKind.NonMaxSuppression &&
            (sourceParameters == null || sourceParameters.Count == node.Input.Count &&
                sourceParameters.All(tensor => tensor == null)))
            return staticParameter == null && sliceParameters == null && padParameters == null &&
                resizeParameters == null && columnParameters == null
                ? ReadSelection(node, kind, inputRank, output) : null;
        if (kind is OperationKind.DFT or OperationKind.STFT)
            return output == 0 && staticParameter == null && sliceParameters == null &&
                padParameters == null && resizeParameters == null && columnParameters == null
                ? ReadSpectrum(node, kind, opset, inputRank, sourceParameters) : null;
        if (kind is OperationKind.SoftmaxCrossEntropyLoss or OperationKind.NegativeLogLikelihoodLoss)
        {
            if (inputRank is < 2 or > 32 || !Accepts(node, "reduction", "ignore_index") ||
                node.Input.Count is not (2 or 3) || node.Input[0].Length == 0 || node.Input[1].Length == 0 ||
                node.Output is not [{ Length: > 0 }] || staticParameter != null || sliceParameters != null ||
                padParameters != null || resizeParameters != null || columnParameters != null) return null;
            LossReduction? mode = node.Attribute.FirstOrDefault(a => a.Name == "reduction")?.S.ToStringUtf8() switch
            {
                null or "mean" => LossReduction.Mean, "none" => LossReduction.None, "sum" => LossReduction.Sum,
                _ => null
            };
            long? ignore = node.Attribute.FirstOrDefault(a => a.Name == "ignore_index")?.I;
            return mode == null ? null : new ClassIndexLoss(kind, mode.Value, ignore,
                node.Input.Count == 3 && node.Input[2].Length != 0,
                negativeIgnoredZero: ignore.HasValue && mode == LossReduction.None);
        }
        if (kind == OperationKind.Col2Im)
            return inputRank == 3 && staticParameter == null && sliceParameters == null &&
                padParameters == null && resizeParameters == null ? ColumnsCall(node, columnParameters) : null;
        if (columnParameters != null) return null;
        if (node.OpType == "Split")
            return sliceParameters == null && padParameters == null && resizeParameters == null
                ? SplitCall(node, opset, inputRank, staticParameter, inputShape, output) : null;
        if (output != 0) return null;
        if (kind == OperationKind.RandomSample)
            return staticParameter == null && sliceParameters == null && padParameters == null && resizeParameters == null
                ? Sampling(node) : null;
        if (RecurrentLayer.Supports(kind))
            return staticParameter == null && sliceParameters == null && padParameters == null && resizeParameters == null
                ? RecurrentCall(node, kind, opset, inputRank) : null;
        if (kind == OperationKind.DynamicQuantizeLinear)
            return staticParameter == null && sliceParameters == null && padParameters == null &&
                resizeParameters == null && node.Input is [{ Length: > 0 }] && node.Attribute.Count == 0 &&
                node.Output is [{ Length: > 0 }, { Length: > 0 }, { Length: > 0 }] &&
                node.Output.Distinct(StringComparer.Ordinal).Count() == 3 && !node.Output.Contains(node.Input[0])
                ? new DynamicQuantization() : null;
        if (kind == OperationKind.TopK)
            return sliceParameters == null && padParameters == null && resizeParameters == null
                ? Selection(node, opset, inputRank, staticParameter) : null;
        if (node.Output.Count != 1) return null;
        if (SignalWindow.Supports(kind))
            return inputRank == 0 && sliceParameters == null && padParameters == null && resizeParameters == null
                ? ReadWindow(node, kind, staticParameter) : null;
        if (kind == OperationKind.MelWeightMatrix && (inputRank != 0 || output != 0)) return null;
        if (kind == OperationKind.NonMaxSuppression && (inputRank != 3 || output != 0)) return null;
        if (kind is OperationKind.Constant or OperationKind.Range or OperationKind.MelWeightMatrix or OperationKind.NonMaxSuppression)
            return staticParameter == null && sliceParameters == null && padParameters == null &&
                resizeParameters == null && columnParameters == null
                ? ReadSource(node, kind, schema.Since!.Value, sourceParameters) : null;
        if (kind is OperationKind.ConstantOfShape or OperationKind.EyeLike or OperationKind.OneHot)
            return sliceParameters == null && padParameters == null && resizeParameters == null
                ? ReadFactory(node, kind, schema.Since!.Value, inputRank, staticParameter) : null;
        if (kind == OperationKind.ReverseSequence)
        {
            if (staticParameter != null || sliceParameters != null || padParameters != null ||
                inputRank is < 2 or > 32 || node.Input is not [{ Length: > 0 }, { Length: > 0 }] ||
                node.Output[0].Length == 0 || !Accepts(node, "batch_axis", "time_axis")) return null;
            long axis = Integer(node, "batch_axis", 1);
            return axis is 0 or 1 && Integer(node, "time_axis", 0) == 1 - axis
                ? new SequenceReversal(axis == 0) : null;
        }
        if (kind == OperationKind.DeformConv)
            return inputRank == 4 && output == 0 && staticParameter == null && sliceParameters == null &&
                padParameters == null && resizeParameters == null ? ReadDeformable(node) : null;
        if (kind == OperationKind.TensorScatter)
            return output == 0 && staticParameter == null && sliceParameters == null &&
                padParameters == null && resizeParameters == null ? ReadCache(node, inputRank) : null;
        if (kind is OperationKind.MaxRoiPool or OperationKind.RoiAlign)
            return inputRank == 4 && staticParameter == null && sliceParameters == null &&
                padParameters == null && resizeParameters == null ? ReadRoi(node, kind, opset) : null;
        if (kind is OperationKind.AffineGrid or OperationKind.GridSample)
            return sliceParameters == null && padParameters == null && resizeParameters == null
                ? ReadGrid(node, kind, opset, inputRank, staticParameter) : null;
        if (kind is OperationKind.MatMulInteger or OperationKind.ConvInteger or
            OperationKind.QLinearMatMul or OperationKind.QLinearConv)
            return staticParameter == null && sliceParameters == null && padParameters == null && resizeParameters == null
                ? QuantizedProductCall(node, kind, inputRank) : null;
        if (kind is OperationKind.QuantizeLinear or OperationKind.DequantizeLinear)
            return staticParameter == null && sliceParameters == null && padParameters == null && resizeParameters == null
                ? Quantization(node, schema, inputRank, kind == OperationKind.QuantizeLinear) : null;
        if (kind == OperationKind.InactiveDropout)
        {
            if (node.Input is not [{ Length: > 0 }] || node.Output[0].Length == 0 || staticParameter != null ||
                sliceParameters != null || padParameters != null || resizeParameters != null ||
                (opset < 12 ? !Accepts(node, "ratio") : node.Attribute.Count != 0)) return null;
            float ratio = Float(node, "ratio", .5f);
            return ratio is >= 0 and < 1 ? new InactiveDropout(ratio) : null;
        }
        if (kind == OperationKind.RotaryEmbedding)
        {
            if (staticParameter != null || sliceParameters != null || padParameters != null || resizeParameters != null ||
                inputRank is not (3 or 4) || node.Input.Count is < 3 or > 4 || node.Input.Take(3).Any(string.IsNullOrEmpty) ||
                node.Output[0].Length == 0 || !Accepts(node, "interleaved", "rotary_embedding_dim", "num_heads"))
                return null;
            long pairs = Integer(node, "interleaved", 0);
            long channels = Integer(node, "rotary_embedding_dim", 0);
            long heads = Integer(node, "num_heads", 0);
            if (pairs is not (0 or 1) || channels is < 0 or > int.MaxValue || (channels & 1) != 0 ||
                heads is < 0 or > int.MaxValue || heads == 0 && (inputRank == 3 || node.Attribute.Any(a => a.Name == "num_heads")))
                return null;
            return new RotaryEmbedding(node.Input.Count == 4 && node.Input[3].Length != 0, pairs == 1, (int)channels,
                heads == 0 ? null : (int)heads);
        }
        if (kind == OperationKind.Attention)
            return staticParameter == null && sliceParameters == null && padParameters == null && resizeParameters == null
                ? AttentionCall(node, opset, inputRank) : null;
        if (kind == OperationKind.Resize)
        {
            if (staticParameter != null || sliceParameters != null || padParameters != null) return null;
            return node.OpType == "Upsample"
                ? Upsample(node, schema.Since!.Value, inputRank, resizeParameters)
                : Resize(node, opset, inputRank, resizeParameters);
        }
        if (resizeParameters != null) return null;
        if (node.OpType == "CenterCropPad")
            return sliceParameters == null && padParameters == null
                ? CenterCropPad(node, inputRank, inputShape, staticParameter) : null;
        if (kind == OperationKind.Pad)
            return staticParameter == null && sliceParameters == null ? Padding(node, opset, inputRank, padParameters) : null;
        if (padParameters != null) return null;
        if (kind == OperationKind.Slice)
            return staticParameter == null ? Slice(node, opset, inputRank, sliceParameters) : null;
        if (kind is >= OperationKind.ReduceSum and <= OperationKind.ReduceSumSquare)
            return sliceParameters == null ? ReadReduction(node, kind, opset, inputRank, staticParameter) : null;
        if (kind == OperationKind.Einsum)
        {
            if (sliceParameters != null || staticParameter != null || !Accepts(node, "equation") ||
                node.Attribute is not [{ S.Length: <= 4096 } equation] || node.Input.Any(string.IsNullOrEmpty))
                return null;
            try
            {
                var sum = new EinsteinSum(equation.S.ToStringUtf8());
                return sum.Accepts(node.Input.Count) ? sum : null;
            }
            catch (InvalidDataException) { return null; }
        }
        if (kind == OperationKind.Trilu)
        {
            if (sliceParameters != null || inputRank is < 2 or > 32 || node.Input.Count is < 1 or > 2 ||
                node.Input[0].Length == 0 || !Accepts(node, "upper") || Integer(node, "upper", 1) is not (0 or 1))
                return null;
            bool upper = Integer(node, "upper", 1) == 1;
            if (node.Input.Count == 1 || node.Input[1].Length == 0)
                return staticParameter == null ? new Triangle(upper) : null;
            if (staticParameter == null || staticParameter.Name != node.Input[1] ||
                staticParameter.DataType != (int)ScalarType.Int64 ||
                IndexVector(staticParameter, scalar: true) is not [var offset]) return null;
            return new Triangle(upper, offset);
        }
        if (sliceParameters != null || node.Input.Any(string.IsNullOrEmpty) &&
            !(node.OpType == "Clip" && node.Input is [{ Length: > 0 }, "", { Length: > 0 }])) return null;
        var count = node.Input.Count;
        if (BitTransform.Supports(kind))
        {
            if (staticParameter != null || string.IsNullOrEmpty(node.Output[0])) return null;
            if (kind == OperationKind.BitShift)
            {
                if (count != 2 || !Accepts(node, "direction") || node.Attribute is not [{ HasS: true } direction])
                    return null;
                return direction.S.ToStringUtf8() switch
                {
                    "LEFT" => new BitTransform(kind),
                    "RIGHT" => new BitTransform(kind, shiftRight: true),
                    _ => null
                };
            }
            var bit = new BitTransform(kind);
            return node.Attribute.Count == 0 && bit.Accepts(count) ? bit : null;
        }
        if (kind == OperationKind.BitCast)
        {
            if (staticParameter != null || count != 1 || node.Attribute is not
                [{ Name: "to", Type: AttributeKind.Int, HasI: true, I: >= 1 and <= int.MaxValue } to]) return null;
            var target = (ScalarType)to.I;
            return TensorBitCast.Supports(target) ? new TensorBitCast(target) : null;
        }
        if (kind is OperationKind.Cast or OperationKind.CastLike)
        {
            if (staticParameter != null || count != (kind == OperationKind.Cast ? 1 : 2) ||
                !Accepts(node, "to", "saturate", "round_mode") ||
                node.Attribute.Any(a => !schema.Attributes.Any(p => p.Name == a.Name)) ||
                Integer(node, "saturate", 1) is not (0 or 1) ||
                node.Attribute.Any(a => a.Name == "round_mode" && a.S.ToStringUtf8() is not ("up" or "down" or "nearest")))
                return null;
            if (kind == OperationKind.CastLike) return new TensorConversion();
            return Integer(node, "to", 0) switch
            {
                (long)ScalarType.Float32 => new TensorConversion(ScalarType.Float32),
                (long)ScalarType.Bool => new TensorConversion(ScalarType.Bool),
                (long)ScalarType.Int64 => new TensorConversion(ScalarType.Int64),
                _ => null
            };
        }
        if (opset < 13)
        {
            if (node.Attribute.Any(a => !schema.Attributes.Any(p => p.Name == a.Name))) return null;
            if (opset < 8 && kind is OperationKind.Max or OperationKind.Min or OperationKind.Sum or OperationKind.Mean)
                return count != 0 && node.Attribute.Count == 0 && staticParameter == null
                    ? new TensorOperation(kind, requireEqualShapes: true) : null;
            if (opset < 11 && kind == OperationKind.Clip)
            {
                if (count != 1 || staticParameter != null || !Accepts(node, "min", "max")) return null;
                float low = Float(node, "min", float.MinValue), high = Float(node, "max", float.MaxValue);
                return low <= high ? new Clip(low, high) : null;
            }
            if (opset < 11 && (kind == OperationKind.Gemm && count != 3 ||
                node.Attribute.Any(a => a.Name == "axis" && a.I < 0 && kind != OperationKind.LpNormalization ||
                    a.Name == "axes" && a.Ints.Any(axis => axis < 0)))) return null;
            if (kind is OperationKind.Squeeze or OperationKind.Unsqueeze)
            {
                if (count != 1 || staticParameter != null || !Accepts(node, "axes")) return null;
                var indices = Vector(node, "axes");
                if (indices.Length == 0 && (kind == OperationKind.Unsqueeze || node.Attribute.Count > 0)) return null;
                return new ShapeTransform(kind, indices);
            }
            if (kind is OperationKind.Softmax or OperationKind.LogSoftmax)
            {
                // Before opset 13, all trailing dimensions were flattened into the softmax
                // axis. Only the final axis is unconditionally equivalent to modern semantics.
                if (count != 1 || staticParameter != null || inputRank < 1 || !Accepts(node, "axis")) return null;
                long axis = Integer(node, "axis", 1);
                return axis == -1 || axis == inputRank - 1 ? new AxisOperation(kind, -1) : null;
            }
        }
        if (kind is OperationKind.CumSum or OperationKind.CumProd)
        {
            if (count != 2 || inputRank is < 1 or > 32 || !Accepts(node, "exclusive", "reverse") ||
                staticParameter == null || staticParameter.Name != node.Input[1] ||
                kind == OperationKind.CumProd && staticParameter.Dims.Count != 0 ||
                IndexVector(staticParameter, scalar: true) is not [var dimension] ||
                dimension < -inputRank || dimension >= inputRank ||
                node.Attribute.Any(a => a.I is not (0 or 1))) return null;
            bool exclusive = Integer(node, "exclusive", 0) == 1, reverse = Integer(node, "reverse", 0) == 1;
            return kind == OperationKind.CumProd ? new CumulativeProduct(dimension, exclusive, reverse) :
                new CumulativeSum(dimension, exclusive, reverse);
        }
        if (kind == OperationKind.Tile)
        {
            if (count != 2 || node.Attribute.Count != 0 || inputRank is < 1 or > 32 ||
                staticParameter == null || staticParameter.Name != node.Input[1] ||
                staticParameter.DataType != (int)ScalarType.Int64 ||
                IndexVector(staticParameter) is not { } counts || counts.Length != inputRank ||
                counts.Any(n => n is < 1 or > int.MaxValue)) return null;
            return new TensorTiling(counts);
        }
        if (kind is OperationKind.Reshape or OperationKind.Squeeze or OperationKind.Unsqueeze or OperationKind.Expand)
            return Transform(node, kind, staticParameter);
        if (staticParameter != null) return null;
        if (kind is OperationKind.ArgMax or OperationKind.ArgMin)
        {
            if (count != 1 || inputRank is < 1 or > 32 || !Accepts(node, "axis", "keepdims", "select_last_index") ||
                opset < 12 && node.Attribute.Any(a => a.Name == "select_last_index")) return null;
            long axis = Integer(node, "axis", 0), keep = Integer(node, "keepdims", 1), last = Integer(node, "select_last_index", 0);
            if (axis < -inputRank || axis >= inputRank || keep is not (0 or 1) || last is not (0 or 1)) return null;
            return new IndexReduction(kind, axis, keep != 0, last != 0);
        }
        if (kind == OperationKind.Hardmax)
        {
            if (count != 1 || inputRank is < 1 or > 32 || !Accepts(node, "axis")) return null;
            long axis = Integer(node, "axis", opset >= 13 ? -1 : 1);
            // Earlier revisions coerce every dimension from the chosen axis on into a single vector.
            if (axis < -inputRank || axis >= inputRank || opset < 13 && axis != -1 && axis != inputRank - 1) return null;
            return new AxisOperation(kind, axis);
        }
        if (kind == OperationKind.Size)
            return count == 1 && node.Attribute.Count == 0 ? new TensorExtent(kind) : null;
        if (kind == OperationKind.Shape)
        {
            if (count != 1 || inputRank is < 1 or > 32 || opset < 15 && node.Attribute.Count != 0 ||
                !Accepts(node, "start", "end")) return null;
            var extent = new TensorExtent(kind, Integer(node, "start", 0), Integer(node, "end", long.MaxValue));
            return extent.Slice(inputRank).Length > 0 ? extent : null;
        }
        if (kind is OperationKind.Gather or OperationKind.GatherElements)
            return count == 2 && Accepts(node, "axis") ? new GatherOperation(kind, Integer(node, "axis", 0)) : null;
        if (kind == OperationKind.GatherND)
        {
            long batch = Integer(node, "batch_dims", 0);
            return count == 2 && batch is >= 0 and < 32 && batch < inputRank && Accepts(node, "batch_dims")
                ? new IndexedOperation(kind, (int)batch) : null;
        }
        if (kind is OperationKind.ScatterND or OperationKind.ScatterElements)
        {
            if (count != 3 || inputRank < 1 || !Accepts(node, "axis", "reduction") ||
                kind == OperationKind.ScatterND && node.Attribute.Any(a => a.Name == "axis")) return null;
            long axis = Integer(node, "axis", 0);
            if (axis < -inputRank || axis >= inputRank) return null;
            var reduction = node.Attribute.FirstOrDefault(a => a.Name == "reduction")?.S.ToStringUtf8() switch
            {
                null => ScatterReduction.None,
                "none" when opset >= 16 => ScatterReduction.None,
                "add" when opset >= 16 => ScatterReduction.Add,
                "mul" when opset >= 16 => ScatterReduction.Mul,
                "min" when opset >= 18 => ScatterReduction.Min,
                "max" when opset >= 18 => ScatterReduction.Max,
                _ => (ScatterReduction?)null
            };
            return reduction is { } value ? new IndexedOperation(kind, axis: axis, reduction: value) : null;
        }
        if (kind is OperationKind.DepthToSpace or OperationKind.SpaceToDepth)
        {
            long factor = Integer(node, "blocksize", 0);
            if (count != 1 || inputRank != 4 || factor is < 1 or > int.MaxValue) return null;
            if (kind == OperationKind.SpaceToDepth || opset < 11)
                return Accepts(node, "blocksize") ? new ChannelRearrangement(kind, factor) : null;
            if (!Accepts(node, "blocksize", "mode")) return null;
            return node.Attribute.FirstOrDefault(a => a.Name == "mode")?.S.ToStringUtf8() switch
            {
                null or "DCR" => new ChannelRearrangement(kind, factor),
                "CRD" => new ChannelRearrangement(kind, factor, BlockOrder.Crd),
                _ => null
            };
        }
        if (kind is OperationKind.LRN or OperationKind.LpNormalization or OperationKind.MeanVarianceNormalization or
            OperationKind.GlobalLpPool)
            return SpatialNorm(node, inputRank, kind);
        if (kind is OperationKind.GroupNormalization or OperationKind.InstanceNormalization)
        {
            if (count != 3 || inputRank < 3) return null;
            float epsilon = Float(node, "epsilon", 1e-5f);
            if (!float.IsFinite(epsilon) || epsilon <= 0) return null;
            if (kind == OperationKind.InstanceNormalization)
                return Accepts(node, "epsilon") ? new ChannelNormalization(kind, null, epsilon) : null;
            // Before v21 ONNX applied a single scale and bias per group, not per channel.
            if (opset < 21 || !Accepts(node, "num_groups", "stash_type", "epsilon") ||
                Integer(node, "stash_type", 1) != 1) return null;
            long groups = Integer(node, "num_groups", 0);
            return groups > 0 ? new ChannelNormalization(kind, groups, epsilon) : null;
        }
        if (kind is OperationKind.LayerNormalization or OperationKind.RMSNormalization or OperationKind.BatchNormalization)
            return Norm(node, opset, kind);
        if (kind == OperationKind.Det)
            return count == 1 && inputRank is >= 2 and <= 32 && node.Output[0].Length != 0 &&
                node.Attribute.Count == 0 ? new TensorOperation(kind) : null;
        if (kind == OperationKind.Gemm)
        {
            if (count is not (2 or 3) || inputRank != 2 || !Accepts(node, "alpha", "beta", "transA", "transB"))
                return null;
            long a = Integer(node, "transA", 0), b = Integer(node, "transB", 0);
            return a is 0 or 1 && b is 0 or 1
                ? new Gemm(a == 1, b == 1, count == 3, Float(node, "alpha", 1), Float(node, "beta", 1)) : null;
        }
        if (kind == OperationKind.Gelu)
        {
            if (count != 1 || !Accepts(node, "approximate")) return null;
            return node.Attribute.FirstOrDefault()?.S.ToStringUtf8() switch
            {
                null or "none" => new Gelu(),
                "tanh" => new Gelu(true),
                _ => null
            };
        }
        if (kind == OperationKind.Swish)
            return count == 1 && Accepts(node, "alpha") ? new Swish(Float(node, "alpha", 1)) : null;
        if (kind == OperationKind.Clip)
            return count is >= 1 and <= 3 && node.Attribute.Count == 0 ? new Clip(count >= 2 && node.Input[1] != "", count == 3) : null;
        if (kind == OperationKind.MaxUnpool)
        {
            // An explicit output_shape changes both the shape rule and the interpretation
            // of padding. Keep that third-input variant in the source backend.
            if (count != 2 || inputRank is not (4 or 5) || node.Output is not [{ Length: > 0 }] ||
                !Accepts(node, "kernel_shape", "strides", "pads") ||
                node.Attribute.Any(a => a.Type != AttributeKind.Ints)) return null;
            int spatial = inputRank - 2;
            var kernel = Vector(node, "kernel_shape");
            var strides = Vector(node, "strides");
            var pads = Vector(node, "pads");
            if (kernel.Length != spatial || node.Attribute.Any(a => a.Name == "strides") && strides.Length != spatial ||
                node.Attribute.Any(a => a.Name == "pads") && pads.Length != 2 * spatial) return null;
            try { return new MaxUnpooling(new Pooling(OperationKind.MaxPool, kernel, strides, pads, [])); }
            catch (InvalidDataException) { return null; }
        }
        if (kind is OperationKind.AveragePool or OperationKind.MaxPool or OperationKind.LpPool)
            return Pool(node, opset, inputRank, kind);
        if (kind is >= OperationKind.Elu and <= OperationKind.Shrink)
        {
            if (count != 1) return null;
            var (first, second) = Coefficients(kind);
            float? alpha = null, beta = null;
            foreach (var attribute in node.Attribute)
            {
                if (attribute.RefAttrName.Length != 0 || !attribute.HasF || attribute.Type != AttributeKind.Float ||
                    !float.IsFinite(attribute.F) || attribute.Name.Length == 0) return null;
                if (attribute.Name == first && !alpha.HasValue) alpha = attribute.F;
                else if (attribute.Name == second && !beta.HasValue) beta = attribute.F;
                else return null;
            }
            return new ActivationOperation(kind, alpha, beta);
        }
        if (kind is >= OperationKind.IsInf and <= OperationKind.GlobalMaxPool)
        {
            if (kind == OperationKind.Mod)
            {
                if (!Accepts(node, "fmod") || Integer(node, "fmod", 0) != 1) return null;
            }
            else if (kind == OperationKind.IsInf)
            {
                long negative = Integer(node, "detect_negative", 1), positive = Integer(node, "detect_positive", 1);
                if (count != 1 || !Accepts(node, "detect_negative", "detect_positive") ||
                    negative is not (0 or 1) || positive is not (0 or 1) || (negative | positive) == 0) return null;
                if (negative != positive) return new SignedInfinity(positive != 0);
            }
            else if (node.Attribute.Count != 0) return null;
            var primitive = new TensorOperation(kind);
            return primitive.Accepts(count) ? primitive : null;
        }
        if (kind <= OperationKind.MatMul)
        {
            if (node.Attribute.Count != 0) return null;
            var kernel = new TensorOperation(kind);
            return kernel.Accepts(count) ? kernel : null;
        }

        if (kind == OperationKind.Transpose)
        {
            if (count != 1 || inputRank is < 0 or > 32 || !Accepts(node, "perm")) return null;
            var permutation = Vector(node, "perm");
            if (permutation.Length == 0) permutation = Enumerable.Range(0, inputRank).Reverse().Select(i => (long)i).ToArray();
            if (permutation.Length != inputRank) return null;
            return new Transpose(permutation);
        }

        if (kind is not (OperationKind.Conv or OperationKind.ConvTranspose))
        {
            if (!Accepts(node, "axis") || kind == OperationKind.Concat && node.Attribute.Count == 0)
                return null;
            var op = new AxisOperation(kind, Integer(node, "axis", kind == OperationKind.Flatten ? 1 : -1));
            return op.Accepts(count) ? op : null;
        }

        return ConvolutionCall(node, inputRank, count, kind == OperationKind.ConvTranspose);
    }

    private static ConvolutionOperation? ConvolutionCall(NodeProto node, int inputRank, int count, bool transpose)
    {
        if (count is not (2 or 3) || inputRank is < 3 or > 5 ||
            !Accepts(node, "strides", "pads", "dilations", "group", "auto_pad", "kernel_shape",
                "output_padding", "output_shape") ||
            !transpose && node.Attribute.Any(a => a.Name is "output_padding" or "output_shape") ||
            node.Attribute.Any(a => a.Type == AttributeKind.Ints && a.Ints.Count == 0)) return null;
        var mode = node.Attribute.FirstOrDefault(a => a.Name == "auto_pad")?.S.ToStringUtf8() switch
        {
            null or "" or "NOTSET" => PaddingMode.Explicit,
            "VALID" => PaddingMode.Valid,
            "SAME_UPPER" => PaddingMode.SameUpper,
            "SAME_LOWER" => PaddingMode.SameLower,
            _ => throw new InvalidDataException("Unknown convolution padding.")
        };
        var pads = Vector(node, "pads");
        if (pads.Length != 0 && (pads.Length != (inputRank - 2) * 2 || mode != PaddingMode.Explicit))
            return null;
        int rank = inputRank - 2;
        long convolutionGroups = Integer(node, "group", 1);
        var strides = Vector(node, "strides");
        var dilation = Vector(node, "dilations");
        var filter = Vector(node, "kernel_shape");
        return transpose
            ? new TransposedConvolution(rank, convolutionGroups, count == 3, strides, pads, dilation,
                Vector(node, "output_padding"), mode, Vector(node, "output_shape"), filter)
            : new Convolution(rank, convolutionGroups, count == 3, strides, pads, dilation, mode, filter);
    }

    internal static (string First, string Second) Coefficients(OperationKind kind) => kind switch
    {
        OperationKind.Shrink => ("lambd", "bias"),
        OperationKind.Selu => ("alpha", "gamma"),
        OperationKind.HardSigmoid => ("alpha", "beta"),
        OperationKind.HardSwish or OperationKind.Mish or OperationKind.Softsign => ("", ""),
        _ => ("alpha", "")
    };

    private static SpatialPooling? Pool(NodeProto node, long opset, int rank, OperationKind kind)
    {
        bool average = kind == OperationKind.AveragePool, lp = kind == OperationKind.LpPool;
        if (lp && (opset < 18 && node.Attribute.Any(a => a.Name is "ceil_mode" or "dilations") ||
            node.Output[0].Length == 0)) return null;
        if (node.Input.Count != 1 || rank is < 3 or > 5 ||
            !Accepts(node, "kernel_shape", "strides", "pads", "dilations", "auto_pad", "ceil_mode",
                average ? "count_include_pad" : lp ? "p" : "storage_order") ||
            Integer(node, "ceil_mode", 0) != 0 || Integer(node, "storage_order", 0) != 0 ||
            Integer(node, "count_include_pad", 0) is not (0 or 1) ||
            node.Attribute.FirstOrDefault(a => a.Name == "auto_pad")?.S.ToStringUtf8() is not (null or "NOTSET"))
            return null;
        var kernel = Vector(node, "kernel_shape");
        var pads = Vector(node, "pads");
        var dilations = Vector(node, "dilations");
        var strides = Vector(node, "strides");
        if (kernel.Length != rank - 2 || pads.Length != 0 && pads.Length != 2 * kernel.Length ||
            dilations.Length != 0 && (dilations.Length != kernel.Length || average && opset < 19) ||
            strides.Length != 0 && strides.Length != kernel.Length) return null;
        if (lp)
        {
            long order = Integer(node, "p", 2);
            return order is >= 1 and <= 8 ? new LpPooling(kernel, strides, pads, dilations, order) : null;
        }
        return new Pooling(kind, kernel, strides, pads, dilations, Integer(node, "count_include_pad", 0) == 1);
    }

    private static Normalization? Norm(NodeProto node, long opset, OperationKind kind)
    {
        float epsilon = Float(node, "epsilon", 1e-5f);
        if (!float.IsFinite(epsilon) || epsilon <= 0) return null;
        if (kind == OperationKind.BatchNormalization)
        {
            if (node.Input.Count != 5 || !Accepts(node, "epsilon", "momentum", "training_mode") ||
                Integer(node, "training_mode", 0) != 0 ||
                opset < 14 && node.Attribute.Any(a => a.Name == "training_mode")) return null;
            return new(kind, 1, epsilon, true);
        }
        if (!Accepts(node, "axis", "epsilon", "stash_type") || Integer(node, "stash_type", 1) != 1 ||
            node.Input.Count != 2 && !(kind == OperationKind.LayerNormalization && node.Input.Count == 3))
            return null;
        return new(kind, Integer(node, "axis", -1), epsilon, node.Input.Count == 3);
    }

    private static SliceOperation? Slice(NodeProto node, long opset, int rank, IReadOnlyList<TensorProto?>? parameters)
    {
        if (rank is < 1 or > 32 || node.Input.Count == 0 || node.Input[0].Length == 0) return null;
        long[] starts, ends, axes, steps;
        if (opset < 10)
        {
            if (node.Input.Count != 1 || parameters != null || !Accepts(node, "starts", "ends", "axes")) return null;
            starts = Vector(node, "starts");
            ends = Vector(node, "ends");
            axes = Vector(node, "axes");
            if (axes.Length == 0 && node.Attribute.Any(a => a.Name == "axes")) return null;
            steps = [];
        }
        else
        {
            // Entries are positional after data. A null means an omitted optional parameter
            // only when the corresponding ONNX input name is empty.
            if (node.Input.Count is < 3 or > 5 || node.Attribute.Count != 0 ||
                parameters == null || parameters.Count != node.Input.Count - 1) return null;
            long[][] vectors = [[], [], [], []];
            for (int i = 0; i < parameters.Count; ++i)
            {
                var name = node.Input[i + 1];
                var value = parameters[i];
                if (name.Length == 0 && i >= 2 && value == null) continue;
                if (name.Length == 0 || value == null || value.Name != name ||
                    value.DataType != parameters[0]?.DataType || IndexVector(value) is not { } values) return null;
                vectors[i] = values;
            }
            (starts, ends, axes, steps) = (vectors[0], vectors[1], vectors[2], vectors[3]);
        }
        if (axes.Length == 0 && starts.Length != rank ||
            opset < 11 && (axes.Any(a => a < 0) || steps.Any(step => step < 0))) return null;
        try { return new SliceOperation(rank, starts, ends, axes, steps); }
        catch (InvalidDataException) { return null; }
    }

    private static long[]? IndexVector(TensorProto tensor, int maxLength = 32, bool scalar = false)
    {
        if ((scalar ? tensor.Dims.Count != 0 : tensor.Dims is not [>= 1] || tensor.Dims[0] > maxLength) ||
            tensor.ExternalData.Count != 0 || tensor.Segment != null ||
            tensor.DataLocation == TensorProto.Types.DataLocation.External || tensor.FloatData.Count != 0 ||
            tensor.DoubleData.Count != 0 || tensor.Uint64Data.Count != 0 || tensor.StringData.Count != 0) return null;
        int length = scalar ? 1 : (int)tensor.Dims[0];
        bool wide = tensor.DataType == (int)TensorProto.Types.DataType.Int64;
        if (!wide && tensor.DataType != (int)TensorProto.Types.DataType.Int32) return null;
        if (tensor.RawData.Length == 0)
        {
            if (wide) return tensor.Int32Data.Count == 0 && tensor.Int64Data.Count == length
                ? tensor.Int64Data.ToArray() : null;
            return tensor.Int64Data.Count == 0 && tensor.Int32Data.Count == length
                ? tensor.Int32Data.Select(v => (long)v).ToArray() : null;
        }
        int width = wide ? sizeof(long) : sizeof(int);
        if (tensor.RawData.Length != length * width || tensor.Int64Data.Count != 0 || tensor.Int32Data.Count != 0)
            return null;
        var result = new long[length];
        for (int i = 0; i < length; ++i)
        {
            var bytes = tensor.RawData.Span[(i * width)..];
            result[i] = wide ? System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(bytes)
                : System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(bytes);
        }
        return result;
    }

    private static ShapeTransform? Transform(NodeProto node, OperationKind kind, TensorProto? parameter)
    {
        if (kind == OperationKind.Reshape)
        {
            if (!Accepts(node, "allowzero") || Integer(node, "allowzero", 0) != 0) return null;
        }
        else if (node.Attribute.Count != 0) return null;
        if (kind == OperationKind.Squeeze && node.Input.Count == 1 && parameter == null)
            return new(kind, []);
        if (node.Input.Count != 2 || parameter == null || parameter.Name != node.Input[1] ||
            parameter.DataType != (int)ScalarType.Int64 || parameter.Dims is not [>= 0 and <= 32] ||
            parameter.ExternalData.Count != 0 || parameter.Segment != null ||
            parameter.DataLocation == TensorProto.Types.DataLocation.External ||
            parameter.FloatData.Count != 0 || parameter.Int32Data.Count != 0 || parameter.DoubleData.Count != 0 ||
            parameter.Uint64Data.Count != 0 || parameter.StringData.Count != 0) return null;
        int length = (int)parameter.Dims[0];
        if (length == 0 && kind is OperationKind.Squeeze or OperationKind.Unsqueeze) return null;
        if (parameter.RawData.Length == 0)
            return parameter.Int64Data.Count == length ? new(kind, parameter.Int64Data.ToArray()) : null;
        if (parameter.RawData.Length != length * sizeof(long) || parameter.Int64Data.Count != 0)
            return null;
        var values = new long[length];
        for (int i = 0; i < length; ++i)
            values[i] = System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(parameter.RawData.Span[(i * 8)..]);
        return new(kind, values);
    }

    private static Attention? AttentionCall(NodeProto node, long opset, int rank)
    {
        if (rank is not (3 or 4) || node.Input.Count is < 3 or > 6 ||
            node.Input.Take(3).Any(string.IsNullOrEmpty) || node.Output[0].Length == 0 ||
            !Accepts(node, "scale", "is_causal", "softcap", "softmax_precision", "q_num_heads",
                "kv_num_heads", "qk_matmul_output_mode") ||
            Integer(node, "is_causal", 0) is not (0 or 1) || Integer(node, "softmax_precision", 1) != 1 ||
            Integer(node, "qk_matmul_output_mode", 0) is < 0 or > 3) return null;
        bool Has(int slot) => node.Input.Count > slot && node.Input[slot].Length != 0;
        bool masked = Has(3), past = Has(4);
        if (past != Has(5)) return null;
        long heads = Integer(node, "q_num_heads", 0);
        long shared = Integer(node, "kv_num_heads", 0);
        if (rank == 3 && (heads is <= 0 or > int.MaxValue || shared is <= 0 or > int.MaxValue || heads % shared != 0) ||
            rank == 4 && node.Attribute.Any(a => a.Name is "q_num_heads" or "kv_num_heads")) return null;
        float? scale = node.Attribute.FirstOrDefault(a => a.Name == "scale")?.F;
        float cap = Float(node, "softcap", 0);
        if (scale <= 0 || cap < 0) return null;
        return new(Integer(node, "is_causal", 0) == 1, scale, masked, masked && opset >= 24, cap,
            past, rank == 3 ? (int)heads : null, rank == 3 ? (int)shared : null);
    }

    private static bool Accepts(NodeProto node, params ReadOnlySpan<string> names)
    {
        if (node.Attribute.Count > names.Length) return false;
        int seen = 0;
        foreach (var attribute in node.Attribute)
        {
            int index = names.IndexOf(attribute.Name);
            if (index < 0 || (seen & (1 << index)) != 0 || attribute.RefAttrName.Length != 0) return false;
            seen |= 1 << index;
            bool valid = attribute.Name switch
            {
                "clip" => attribute.Type == AttributeKind.Float && attribute.HasF && float.IsFinite(attribute.F),
                "spatial_scale" => attribute.Type == AttributeKind.Float && attribute.HasF && float.IsFinite(attribute.F),
                "pooled_shape" => attribute.Type == AttributeKind.Ints && attribute.Ints.Count == 2,
                "scales" when node.OpType == "Upsample" => attribute.Type == AttributeKind.Floats && attribute.Floats.Count <= 32,
                "activations" => attribute.Type == AttributeKind.Strings && attribute.Strings.Count is >= 1 and <= 6 &&
                    attribute.Strings.All(value => value.Length <= 16),
                "pads" when node.OpType == "Pad" => attribute.Type == AttributeKind.Ints && attribute.Ints.Count <= 64,
                "split" when node.OpType == "Split" => attribute.Type == AttributeKind.Ints && attribute.Ints.Count is >= 1 and <= 1024,
                "strides" or "pads" or "dilations" or "kernel_shape" or
                "output_padding" or "output_shape" or "axes" or "perm" or "starts" or "ends" =>
                    attribute.Type == AttributeKind.Ints && attribute.Ints.Count <= 32,
                "auto_pad" or "approximate" or "mode" or "padding_mode" or "coordinate_transformation_mode" or "nearest_mode" or
                "keep_aspect_ratio_policy" or "reduction" or "round_mode" or "equation" or "direction" => attribute.Type == AttributeKind.String && attribute.HasS,
                "bias" when node.OpType == "LRN" => attribute.Type == AttributeKind.Float && attribute.HasF && float.IsFinite(attribute.F),
                "min" or "max" or "alpha" or "beta" or "scale" or "softcap" or "epsilon" or "momentum" or "value" or "ratio" =>
                    attribute.Type == AttributeKind.Float && attribute.HasF && float.IsFinite(attribute.F),
                _ => attribute.Type == AttributeKind.Int && attribute.HasI
            };
            if (!valid) return false;
        }
        return true;
    }

    private static long Integer(NodeProto node, string key, long fallback) =>
        node.Attribute.FirstOrDefault(a => a.Name == key)?.I ?? fallback;

    private static float Float(NodeProto node, string key, float fallback) =>
        node.Attribute.FirstOrDefault(a => a.Name == key)?.F ?? fallback;

    private static long[] Vector(NodeProto node, string key) =>
        node.Attribute.FirstOrDefault(a => a.Name == key)?.Ints.ToArray() ?? [];
}
