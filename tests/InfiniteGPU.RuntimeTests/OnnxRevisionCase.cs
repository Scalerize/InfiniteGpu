using System.Runtime.InteropServices;
using Google.Protobuf;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Runtime;
using Onnx;
using Xunit;
using Region = InfiniteGPU.Runtime.TensorRegion;
using AttributeType = Onnx.AttributeProto.Types.AttributeType;

namespace InfiniteGPU.RuntimeTests;

/// <summary>Bind the submitted schema, even when the executable decomposes it into simpler operations.</summary>
internal sealed record OnnxRevisionCase(ModelProto Model, Region Program, Region Rebound, byte[][] Inputs, byte[] Expected)
{
    internal static OnnxRevisionCase Create(LibrarySchema schema, OperationKind kind, int opset,
        ILookup<OperationKind, ProbeKind> probes)
    {
        var probe = new CalibrationProbe(Select(kind, opset, probes), 8);
        var (data, expected) = probe.Data(1);
        var program = probe.Program;
        if (kind is OperationKind.ArgMax or OperationKind.ArgMin)
        {
            // Older ONNX revisions use the first extremum and have no PyTorch NaN rule.
            program = new Region([program.Values[0]], [new(new IndexReduction(kind, 1, false), [0])], [1], 1 << 20);
        }
        if (kind == OperationKind.Gemm && opset < 11)
        {
            // Older Gemm always requires C. A zero bias keeps the independent reference.
            program = new Region([program.Values[0], program.Values[1], new(program.Values[0].Type, [8])],
                [new(new Gemm(false, true, true), [0, 1, 2])], [3], 1 << 20);
            data = [.. data, new byte[8 * sizeof(float)]];
        }
        if (kind == OperationKind.Slice)
        {
            // The first half is also the first projection of a two-way Split.
            int column = schema.Name == "Split" ? 0 : 1;
            var slice = new SliceOperation(2, [0, column], [8, column + 4], [0, 1], [1, 1]);
            program = new Region([program.Values[0]], [new(slice, [0])], [1], 1 << 20);
            for (int row = 0; row < 8; row++)
                data[0].AsSpan((8 * row + column) * sizeof(float), 4 * sizeof(float))
                    .CopyTo(expected.AsSpan(4 * row * sizeof(float)));
            Array.Resize(ref expected, 32 * sizeof(float));
        }
        if (schema.Name == "CenterCropPad")
        {
            var centered = new TensorPadding([-1, 1, -2, 2]);
            program = new Region([program.Values[0]], [new(centered, [0])], [1], 1 << 20);
            expected = new byte[5 * 11 * sizeof(float)];
            for (int row = 0; row < 5; row++)
                data[0].AsSpan((row + 1) * 8 * sizeof(float), 8 * sizeof(float))
                    .CopyTo(expected.AsSpan((row * 11 + 1) * sizeof(float)));
        }
        TensorProto? staticSize = null;
        if (kind == OperationKind.ConstantOfShape)
        {
            staticSize = new TensorProto { Name = RegionModel.Name(0), Dims = { 2 }, DataType = 7, Int64Data = { 8, 3 } };
            program = new Region([new(ScalarType.Int64, [2])], [new(program.Steps[0].Operation, [0])], [1], 1 << 20);
            data = [MemoryMarshal.AsBytes(new long[] { 8, 3 }.AsSpan()).ToArray()];
        }
        if (program.Steps[0].Operation is SignalWindow window)
        {
            staticSize = new TensorProto { Name = RegionModel.Name(0), DataType = 7, Int64Data = { window.Length } };
            program = new Region([new(ScalarType.Int64, [])], [new(window, [0])], [1], 1 << 20);
            data = [BitConverter.GetBytes((long)window.Length)];
        }
        var model = Source(schema, opset, kind, program, data, expected, staticSize);
        var node = Assert.Single(model.Graph.Node);
        if (kind == OperationKind.Clip && opset < 11)
        {
            // Opset 6 encodes scalar bounds in attributes.
            model.Graph.Input.RemoveAt(2);
            model.Graph.Input.RemoveAt(1);
            node.Input.RemoveAt(2);
            node.Input.RemoveAt(1);
            node.Attribute.Add(new AttributeProto { Name = "min", Type = AttributeType.Float, F = -.25f });
            node.Attribute.Add(new AttributeProto { Name = "max", Type = AttributeType.Float, F = .375f });
            data = [data[0]];
            program = new Region([program.Values[0]], [new(new Clip(-.25f, .375f), [0])], [1], 1 << 20);
            node.Output[0] = model.Graph.Output[0].Name = RegionModel.Name(1);
        }
        if (kind == OperationKind.TopK && opset < 11)
        {
            node.Attribute.Remove(node.Attribute.Single(a => a.Name == "sorted"));
            node.Attribute.Remove(node.Attribute.Single(a => a.Name == "largest"));
            if (opset < 10)
            {
                node.Attribute.Add(new AttributeProto { Name = "k", Type = AttributeType.Int,
                    I = model.Graph.Initializer.Single().Int64Data.Single() });
                node.Input.RemoveAt(1);
                model.Graph.Initializer.Clear();
            }
        }
        if (kind is OperationKind.ArgMax or OperationKind.ArgMin && opset < 12)
            node.Attribute.Remove(node.Attribute.Single(a => a.Name == "select_last_index"));
        if (kind == OperationKind.InactiveDropout)
        {
            Assert.Equal("Identity", node.OpType);
            node.OpType = schema.Name;
        }
        // Opset 9 names this operator Scatter. The current model emits its
        // successor ScatterElements, which has no schema before opset 11.
        if (schema.Name == "Scatter")
        {
            Assert.Equal("ScatterElements", node.OpType);
            node.OpType = schema.Name;
        }
        var operation = Bind(model, node, schema, program, kind, opset, staticSize);
        Assert.Equal(kind, operation.Kind);
        var rebound = new Region(program.Values.Take(program.InputCount).ToArray(),
            [new(operation, program.Steps[0].Inputs)], [program.InputCount], 1 << 20);
        return new(model, program, rebound, data, expected);
    }

    private static ProbeKind Select(OperationKind kind, int opset, ILookup<OperationKind, ProbeKind> probes)
    {
        var type = kind == OperationKind.DequantizeLinear ? ScalarType.UInt8 :
            kind == OperationKind.Equal && opset < 11 ? ScalarType.Bool : ScalarType.Float32;
        return kind switch
        {
            OperationKind.OneHot => new ProbeKind(kind, ScalarType.Int64, ScalarType.Float32)
                { Labels = opset < 11 ? LabelPolicy.IgnoreNegative : LabelPolicy.WrapNegative },
            OperationKind.Cast or OperationKind.CastLike => new(kind, ScalarType.Float32, ScalarType.Bool),
            OperationKind.BitCast => new(kind, ScalarType.Float32, ScalarType.Int32),
            OperationKind.SoftmaxCrossEntropyLoss or OperationKind.NegativeLogLikelihoodLoss =>
                new(kind, ScalarType.Float32) { ClassLoss = new(LossReduction.None, false, false, true) },
            OperationKind.GRU or OperationKind.LSTM or OperationKind.RNN =>
                new(kind, ScalarType.Float32) { Recurrence = new(RecurrentLayout.Grouped, RecurrentDirection.Forward, false) },
            OperationKind.MaxUnpool => new ProbeKind(kind, ScalarType.Float32) { SpatialRank = 2 },
            // The revision oracle needs the original one-node Resize. A filtered resize
            // compiles to an interpolation graph and is covered by the dedicated resize tests.
            OperationKind.Resize => new(kind, ScalarType.Float32),
            OperationKind.GridSample => new(kind, ScalarType.Float32) { Grid = new(4, false) },
            OperationKind.RoiAlign => new(kind, ScalarType.Float32) { Roi = new(opset >= 16, false, false) },
            OperationKind.NonMaxSuppression => new(kind, ScalarType.Float32, ScalarType.Int64),
            OperationKind.Attention => new(kind, ScalarType.Float32),
            // ONNX requires Scale. Unit-scale probes model ATen calls without a scale operand.
            OperationKind.LayerNormalization or OperationKind.RMSNormalization or
                OperationKind.GroupNormalization => new(kind, ScalarType.Float32),
            OperationKind.Constant or OperationKind.Range or OperationKind.ConstantOfShape => new(kind, ScalarType.Float32, ScalarType.Float32),
            _ when opset < 13 => new(kind, type),
            _ => probes[kind].First()
        };
    }

    private static ModelProto Source(LibrarySchema schema, int opset, OperationKind kind, Region program,
        byte[][] data, byte[] expected, TensorProto? staticSize)
    {
        var model = ModelProto.Parser.ParseFrom(RegionModel.Compile(program, default));
        model.OpsetImport.Single().Version = opset;
        if (kind == OperationKind.Attention)
        {
            // The common graph lowers to matmul + softmax. Exercise each
            // original ONNX revision independently with the three rank-4 inputs.
            Assert.Equal(new Attention(), program.Steps[0].Operation);
            Assert.Equal(3, model.Graph.Input.Count);
            model.Graph.Node.Clear();
            model.Graph.Initializer.Clear();
            model.Graph.Node.Add(new NodeProto
            {
                OpType = schema.Name,
                Input = { model.Graph.Input.Select(input => input.Name) },
                Output = { model.Graph.Output.Single().Name }
            });
        }
        if (program.Steps[0].Operation is SpectralTransform spectrum)
            SpectralSignatureTests.Source(model, spectrum, opset);
        if (program.Steps[0].Operation is MelFilterBank bank)
            MelFilterTests.Source(model, bank);
        if (program.Steps[0].Operation is CacheUpdate cache)
            CacheUpdateTests.Source(model, cache);
        if (program.Steps[0].Operation is DeformableConvolution deformation)
            DeformableTests.Source(model, deformation);
        if (program.Steps[0].Operation is TopDetection detection)
            DetectionTests.Source(model, detection);
        if (kind == OperationKind.MaxUnpool)
        {
            model.Graph.Node.Clear();
            model.Graph.Initializer.Clear();
            model.Graph.Node.Add(new NodeProto
            {
                OpType = schema.Name, Input = { RegionModel.Name(0), RegionModel.Name(1) },
                Output = { model.Graph.Output[0].Name },
                Attribute =
                {
                    new AttributeProto { Name = "kernel_shape", Type = AttributeType.Ints, Ints = { 1, 2 } },
                    new AttributeProto { Name = "strides", Type = AttributeType.Ints, Ints = { 1, 2 } }
                }
            });
        }
        if (kind == OperationKind.ReverseSequence)
        {
            // ORT 1.24 skips the output slice for zero-length sequences. The scalar and
            // worker cases check zero explicitly. Compare the native graph on a length of one.
            var reverse = model.Graph.Node[^1];
            reverse.Input[1] = RegionModel.Name(1);
            model.Graph.Node.Clear();
            model.Graph.Node.Add(reverse);
            MemoryMarshal.Cast<byte, long>(data[1])[0] = 1;
        }
        if (kind == OperationKind.CumProd)
        {
            model.Graph.Node.Clear();
            model.Graph.Initializer.Clear();
            model.Graph.Initializer.Add(new TensorProto { Name = "axis", DataType = 7, Int64Data = { 1 } });
            model.Graph.Node.Add(new NodeProto
            {
                OpType = "CumProd", Input = { RegionModel.Name(0), "axis" }, Output = { model.Graph.Output[0].Name }
            });
        }
        if (kind == OperationKind.Range)
        {
            var root = model.Graph.Node[^1];
            Assert.Equal("Range", root.OpType);
            foreach (var constant in model.Graph.Node.Take(3))
            {
                var value = Assert.Single(constant.Attribute).T.Clone();
                value.Name = Assert.Single(constant.Output);
                model.Graph.Initializer.Add(value);
            }
            model.Graph.Node.Clear();
            model.Graph.Node.Add(root);
        }
        if (staticSize != null && SignalWindow.Supports(kind))
        {
            model.Graph.Node.Clear();
            model.Graph.Initializer.Clear();
            model.Graph.Node.Add(new NodeProto
            {
                OpType = schema.Name, Input = { staticSize.Name }, Output = { model.Graph.Output[0].Name }
            });
        }
        else if (staticSize != null)
        {
            var value = new TensorProto { Dims = { 1 }, DataType = 1, FloatData = { -.375f } };
            var source = new NodeProto
            {
                OpType = schema.Name, Input = { staticSize.Name }, Output = { RegionModel.Name(1) },
                Attribute = { new AttributeProto { Name = "value", Type = AttributeType.Tensor, T = value } }
            };
            model.Graph.Node.Clear();
            model.Graph.Initializer.Clear();
            model.Graph.Node.Add(source);
        }
        if (kind == OperationKind.RoiAlign)
        {
            // Exercise the submitted revision's own coordinate default, including the pre-16 shift.
            var attributes = model.Graph.Node.Single().Attribute;
            attributes.Remove(attributes.Single(a => a.Name == "coordinate_transformation_mode"));
        }
        if (kind == OperationKind.GridSample)
        {
            var sample = model.Graph.Node[^1];
            model.Graph.Node.Clear();
            model.Graph.Initializer.Clear();
            sample.Input[1] = model.Graph.Input[1].Name;
            model.Graph.Node.Add(sample);
            if (opset < 20) sample.Attribute.Single(a => a.Name == "mode").S = ByteString.CopyFromUtf8("bilinear");
        }
        if (kind == OperationKind.RotaryEmbedding || kind == OperationKind.GroupNormalization)
        {
            model.Graph.Node.Clear();
            model.Graph.Initializer.Clear();
            var source = new NodeProto { OpType = schema.Name, Output = { model.Graph.Output[0].Name } };
            foreach (var value in model.Graph.Input) source.Input.Add(value.Name);
            if (kind == OperationKind.GroupNormalization)
                source.Attribute.Add(new AttributeProto { Name = "num_groups", Type = AttributeType.Int, I = 2 });
            model.Graph.Node.Add(source);
        }
        if (kind is OperationKind.GRU or OperationKind.LSTM or OperationKind.RNN)
        {
            var cell = model.Graph.Node.Single(n => n.OpType == schema.Name);
            model.Graph.Node.Clear();
            model.Graph.Node.Add(cell);
            model.Graph.Initializer.Clear();
            cell.Output.Clear();
            cell.Output.Add(model.Graph.Output[0].Name);
        }
        if (kind is OperationKind.Cast or OperationKind.CastLike)
        {
            // Exercise the submitted Cast even when its portable lowering is a comparison.
            model.Graph.Node.Clear();
            model.Graph.Initializer.Clear();
            var cast = new NodeProto
            {
                OpType = schema.Name, Input = { RegionModel.Name(0) }, Output = { RegionModel.Name(program.InputCount) }
            };
            if (kind == OperationKind.CastLike) cast.Input.Add(RegionModel.Name(1));
            else cast.Attribute.Add(new AttributeProto { Name = "to", Type = AttributeType.Int, I = (int)program.Values[^1].Type });
            model.Graph.Node.Add(cast);
        }
        if (kind == OperationKind.OneHot)
        {
            // ORT 1.24 wraps negatives even in v9. Compare native values over the
            // agreed domain and exercise negative inputs in TensorFactoryTests.
            var labels = MemoryMarshal.Cast<byte, long>(data[0]);
            for (int j = 0; j < labels.Length; ++j)
                if (opset < 11 && labels[j] < 0) labels[j] = 4;
            model.Graph.Node.Clear();
            model.Graph.Initializer.Add(new TensorProto { Name = "classes", DataType = 7, Int64Data = { 4 } });
            model.Graph.Node.Add(new NodeProto
            {
                OpType = "OneHot", Input = { RegionModel.Name(0), "classes", RegionModel.Name(1) },
                Output = { RegionModel.Name(2) }
            });
        }
        if (kind is OperationKind.DepthToSpace or OperationKind.SpaceToDepth)
        {
            // Both original operators use DCR ordering by default. The portable
            // export deliberately uses a composition for the two possible orders.
            model.Graph.Node.Clear();
            model.Graph.Initializer.Clear();
            model.Graph.Node.Add(new NodeProto
            {
                Name = "native", OpType = schema.Name, Input = { RegionModel.Name(0) },
                Output = { RegionModel.Name(1) }, Attribute = { new AttributeProto
                    { Name = "blocksize", Type = AttributeType.Int, I = 2 } }
            });
            var input = MemoryMarshal.Cast<byte, float>(data[0]);
            var reference = MemoryMarshal.Cast<byte, float>(expected);
            for (int pixel = 0; pixel < 128; pixel++)
            {
                int c = pixel / 64, y = pixel / 8 % 8, x = pixel % 8;
                int packed = ((y % 2 * 2 + x % 2) * 2 + c) * 16 + y / 2 * 4 + x / 2;
                if (kind == OperationKind.DepthToSpace) reference[pixel] = input[packed];
                else reference[packed] = input[pixel];
            }
        }
        if (kind is OperationKind.NegativeLogLikelihoodLoss or OperationKind.SoftmaxCrossEntropyLoss)
            ClassIndexLossTests.UseOriginal(model, ClassIndexLossTests.Node(schema.Name, "none", false, -100));
        if (kind is OperationKind.MeanVarianceNormalization or OperationKind.LpNormalization or OperationKind.GlobalLpPool)
        {
            SpatialNormTests.Source(model, program.Steps[0].Operation);
            model.Graph.Initializer.Clear();
        }
        return model;
    }

    private static PortableOperation Bind(ModelProto model, NodeProto node, LibrarySchema schema, Region program,
        OperationKind kind, int opset, TensorProto? staticSize)
    {
        TensorProto?[]? slices = null;
        TensorProto?[]? padding = null;
        TensorProto?[]? resize = null;
        if (kind == OperationKind.Resize)
        {
            var scales = model.Graph.Initializer.Single();
            if (schema.Name == "Upsample" && opset == 7)
            {
                node.OpType = schema.Name;
                node.Attribute.Clear();
                node.Input.RemoveAt(2);
                node.Input.RemoveAt(1);
                node.Attribute.Add(new AttributeProto { Name = "scales", Type = AttributeType.Floats,
                    Floats = { scales.FloatData } });
                model.Graph.Initializer.Clear();
            }
            else if (opset <= 10)
            {
                node.OpType = schema.Name;
                node.Input.RemoveAt(1);
                node.Attribute.Clear();
                resize = [scales];
            }
            else
            {
                var roi = new TensorProto { Name = "roi", DataType = 1, Dims = { 8 },
                    FloatData = { 0, 0, 0, 0, 1, 1, 1, 1 } };
                node.Input[1] = roi.Name;
                model.Graph.Initializer.Add(roi);
                resize = [roi, scales];
            }
        }
        if (schema.Name == "CenterCropPad")
        {
            node.OpType = schema.Name;
            node.Input.Clear();
            node.Input.Add(RegionModel.Name(0));
            node.Input.Add("shape");
            node.Attribute.Clear();
            model.Graph.Initializer.Clear();
            model.Graph.Initializer.Add(new TensorProto
            {
                Name = "shape", DataType = (int)ScalarType.Int64, Dims = { 2 }, Int64Data = { 5, 11 }
            });
        }
        else if (kind == OperationKind.Pad)
        {
            if (opset < 11)
            {
                node.Input.Clear();
                node.Input.Add(RegionModel.Name(0));
                node.Attribute.Add(new AttributeProto { Name = "pads", Type = AttributeType.Ints,
                    Ints = { model.Graph.Initializer[0].Int64Data } });
                node.Attribute.Add(new AttributeProto { Name = "value", Type = AttributeType.Float,
                    F = model.Graph.Initializer[1].FloatData.Single() });
                model.Graph.Initializer.Clear();
            }
            else padding = [.. model.Graph.Initializer];
        }
        if (schema.Name == "Split")
        {
            node.OpType = "Split";
            node.Input.Clear();
            node.Input.Add(RegionModel.Name(0));
            node.Output.Add("second");
            if (opset >= 18) node.Attribute.Add(new AttributeProto { Name = "num_outputs", Type = AttributeType.Int, I = 2 });
            node.Attribute.Add(new AttributeProto { Name = "axis", Type = AttributeType.Int, I = 1 });
            model.Graph.Initializer.Clear();
        }
        else if (kind == OperationKind.Slice)
        {
            if (opset < 10)
            {
                node.Input.Clear();
                node.Input.Add(RegionModel.Name(0));
                string[] keys = ["starts", "ends", "axes"];
                for (int i = 0; i < keys.Length; i++)
                    node.Attribute.Add(new AttributeProto { Name = keys[i], Type = AttributeType.Ints,
                        Ints = { model.Graph.Initializer[i].Int64Data } });
                model.Graph.Initializer.Clear();
            }
            else slices = [.. model.Graph.Initializer];
        }
        if ((kind is OperationKind.Squeeze or OperationKind.Unsqueeze or OperationKind.ReduceSum && opset < 13) ||
            (kind is > OperationKind.ReduceSum and <= OperationKind.ReduceSumSquare && opset < 18))
        {
            var axis = model.Graph.Initializer.Single();
            node.Input.RemoveAt(1);
            node.Attribute.Add(new AttributeProto { Name = "axes", Type = AttributeType.Ints,
                Ints = { axis.Int64Data } });
            model.Graph.Initializer.Clear();
        }
        Assert.Equal(schema.Name, node.OpType);
        schema.CheckCall(node.Input, node.Output, node.Attribute.Select(a => a.Name));
        TensorProto?[]? sources = kind switch
        {
            OperationKind.Range or OperationKind.MelWeightMatrix => [.. model.Graph.Initializer],
            OperationKind.DFT or OperationKind.STFT or OperationKind.NonMaxSuppression =>
                [.. node.Input.Select(name => model.Graph.Initializer.SingleOrDefault(p => p.Name == name))],
            _ => null
        };
        var operation = OnnxOperations.Normalize(node, opset, program.Values[0].Dimensions.Length,
            slices == null && padding == null && resize == null && sources == null && kind != OperationKind.Col2Im
                ? staticSize ?? model.Graph.Initializer.SingleOrDefault() : null,
            slices, padding, resize, kind == OperationKind.Col2Im ? [.. model.Graph.Initializer] : null,
            inputShape: program.Values[0].Dimensions.AsSpan(),
            sourceParameters: sources);
        Assert.NotNull(operation);
        return operation;
    }
}
