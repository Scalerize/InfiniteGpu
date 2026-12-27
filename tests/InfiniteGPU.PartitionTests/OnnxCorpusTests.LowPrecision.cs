#if TEST_DIRECTML
using System.Text.Json;
using Google.Protobuf;
using InfiniteGPU.Desktop.Services.Inference;
using InfiniteGPU.Desktop.Services.Partitioning;
using Microsoft.ML.OnnxRuntime;
using Onnx;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed partial class OnnxCorpusTests
{
    // This is a separate, derived corpus. The unmodified ONNX tests still report
    // their real low-precision *public* signature and never opt into these wrappers.
    private sealed class InternalConversionFactAttribute : FactAttribute
    {
        public InternalConversionFactAttribute()
        {
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("INFINITEGPU_ONNX_INTERNAL_REPORT")))
                Skip = "Set the local ONNX corpus, provider and INFINITEGPU_ONNX_INTERNAL_REPORT in a separate test host.";
        }
    }

    [InternalConversionFact]
    public void CompareInternalLowPrecisionUsingDensePorts()
    {
        string root = Environment.GetEnvironmentVariable(Variable)!;
        var provider = Provider.Value;
        Assert.NotNull(provider);
        using var report = new StreamWriter(new FileStream(Environment.GetEnvironmentVariable("INFINITEGPU_ONNX_INTERNAL_REPORT")!,
            FileMode.CreateNew, FileAccess.Write, FileShare.Read)) { AutoFlush = true };
        int checkedCases = 0;
        var failures = new List<string>();
        foreach (var directory in Directory.EnumerateDirectories(root, "test_*").Order(StringComparer.Ordinal))
        {
            var model = ModelProto.Parser.ParseFrom(Read(Path.Combine(directory, "model.onnx")));
            var g = model.Graph;
            if (g.Node is not [{ Domain: "" or "ai.onnx", OpType: "Cast" or "CastLike" or "DequantizeLinear" or "QuantizeLinear" } op] ||
                g.Output.Count != 1 || g.Initializer.Count != 0 ||
                !g.Input.Concat(g.Output).Any(v => LowPrecision.IsInternal(v.Type?.TensorType?.ElemType ?? 0)) ||
                (GraphRequirements.Inspect(model)?.CpuOnly == true) != (provider == "extended-cpu")) continue;
            foreach (var data in Directory.EnumerateDirectories(directory, "test_data_set_*").Order(StringComparer.Ordinal))
            {
                string name = Path.GetFileName(directory) + "/" + Path.GetFileName(data);
                string phase = "wrap";
                try
                {
                    var (wrapped, feeds, expected) = DenseWrapper(model, data);
                    phase = "compile";
                    var bytes = wrapped.ToByteArray();
                    var stage = Assert.Single(Compiler.Compile(bytes, feeds, Budget, 1));
                    phase = "admission";
                    var admission = new ExecutionAdmission(stage.ModelBytes, Budget, MaxTensorBytes, default);
                    Assert.Equal(provider == "extended-cpu", admission.RequiresExtendedCpu);
                    var required = feeds.Where(x => stage.InputNames.Contains(x.Name)).ToArray();
                    long peak = admission.Verify(required, default);
                    Assert.True(peak <= stage.EstimatedMemoryBytes);
                    phase = "runtime";
                    var result = Execute(admission.Executable, required, [expected], false, admission);
                    if (result.Error != null) throw new InvalidDataException(result.Error);
                    Assert.Equal(0d, result.Absolute);
                    report.WriteLine(JsonSerializer.Serialize(new
                    {
                        source = name, operation = op.OpType, provider, mode = "fp32-wrapper",
                        originalInputs = g.Input.Select(i => i.Type.TensorType.ElemType),
                        originalOutput = g.Output[0].Type.TensorType.ElemType,
                        wrapped.Graph.Initializer.Count, values = expected.AsTensor<float>().Length,
                        result.Absolute, result.Relative, peak, status = "pass"
                    }, JsonSerializerOptions.Web));
                    checkedCases++;
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    failures.Add($"{name} {phase} {Detail(ex)}");
                    report.WriteLine(JsonSerializer.Serialize(new
                    {
                        source = name, operation = op.OpType, provider, mode = "fp32-wrapper", phase,
                        status = "failed", error = Detail(ex)
                    }));
                }
            }
        }
        log.WriteLine($"Dense wrappers: {checkedCases} passed, {failures.Count} failed.");
        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures.Take(10)));
        Assert.True(checkedCases > 0);
        if (provider == "extended-cpu")
        {
            CheckExponentScale();
            log.WriteLine("Synthetic E8M0 Q/DQ round trip on the CPU extension: exact.");
            foreach (int type in new[] { 25, 26 }) LowPrecisionTests.CheckRows(type, execute: true);
            log.WriteLine("INT2 and UINT2 per-axis Q/DQ through two stages and three uneven input partitions: exact.");
        }
    }

    // Kept out of the public case count and report. This probes the explicit
    // FP32 calculation type on an E8M0 scaling operand and an INT4 activation.
    private static void CheckExponentScale()
    {
        var model = Graphs.Model("activation");
        model.IrVersion = 13;
        model.OpsetImport[0].Version = 25;
        var g = model.Graph;
        g.Input.Add(Tensor("data", 1, 2, 5));
        g.Initializer.Add(new TensorProto { Name = "scale", DataType = 24, Int32Data = { 128 } });
        var quantize = Op("QuantizeLinear", ["data", "scale"], "activation");
        quantize.Attribute.Add([Int("output_dtype", 22), Int("precision", 1)]);
        g.Node.Add(quantize);
        var dequantize = Op("DequantizeLinear", ["activation", "scale"], "result");
        dequantize.Attribute.Add(Int("output_dtype", 1));
        g.Node.Add(dequantize);
        g.Output.Add(Tensor("result", 1, 2, 5));
        float[] exact = [-16, -14, -8, 0, 2, 4, 6, 8, 12, 14];
        var inputs = new[] { Input("data", exact, 2, 5) };
        var stage = Assert.Single(Compiler.Compile(model.ToByteArray(), inputs, Budget, 1));
        var admission = new ExecutionAdmission(stage.ModelBytes, stage.EstimatedMemoryBytes, MaxTensorBytes, default);
        Assert.True(admission.RequiresExtendedCpu);
        admission.Verify(inputs, default);
        var result = Execute(admission.Executable, inputs, [Input("result", exact, 2, 5)], false, admission);
        Assert.Null(result.Error);
        Assert.Equal(0d, result.Absolute);
        static AttributeProto Int(string key, int value) =>
            new() { Name = key, Type = AttributeProto.Types.AttributeType.Int, I = value };
    }

    private static (ModelProto Model, NamedOnnxValue[] Inputs, NamedOnnxValue Expected)
        DenseWrapper(ModelProto source, string data)
    {
        var model = source.Clone();
        var graph = model.Graph;
        var names = new GraphNames(graph, default);
        var feeds = new List<NamedOnnxValue>();
        graph.Input.Clear();
        for (int i = 0; i < source.Graph.Input.Count; ++i)
        {
            var port = source.Graph.Input[i];
            var tensor = ReadPort("input", i, port);
            if (LowPrecision.IsInternal(tensor.DataType))
            {
                // Preserve both raw_data and typed int32_data storage exactly.
                tensor.Name = port.Name;
                graph.Initializer.Add(tensor);
                continue;
            }
            var input = port.Clone();
            if (tensor.DataType != 1)
            {
                input.Type.TensorType.ElemType = 1;
                input.Name = names.Fresh("denseInput");
                graph.Node.Insert(0, PortableKernels.Cast("", input.Name, port.Name, tensor.DataType));
            }
            graph.Input.Add(input);
            feeds.Add(Dense(input.Name, tensor));
        }
        var original = Assert.Single(graph.Output);
        var tensorOut = ReadPort("output", 0, original);
        string value = original.Name;
        if (tensorOut.DataType != 1)
        {
            value = names.NewCast();
            graph.Node.Add(PortableKernels.Cast("", original.Name, value, 1));
        }
        // A live scalar makes the model runnable even when the example has
        // only a packed input, now an initializer. Never replace a public ABI in production.
        string scalar = names.Fresh("factor");
        graph.Input.Add(Tensor(scalar, 1));
        feeds.Add(Input(scalar, new float[] { 1 }));
        var output = original.Clone();
        output.Name = names.Fresh("denseResult");
        output.Type.TensorType.ElemType = 1;
        graph.Node.Add(Op("Mul", [value, scalar], output.Name));
        graph.Output[0] = output;
        return (model, feeds.ToArray(), Dense(output.Name, tensorOut));

        TensorProto ReadPort(string family, int index, ValueInfoProto port)
        {
            var value = TensorProto.Parser.ParseFrom(Read(Path.Combine(data, $"{family}_{index}.pb")));
            Assert.Equal(port.Type.TensorType.ElemType, value.DataType);
            var shape = DenseTensorData.Inline(value);
            Assert.True(TensorLayout.Elements(shape.Dimensions) <= MaxTensorBytes / sizeof(float));
            return value;
        }
    }

    // Independent IEEE/minifloat and packed-integer interpretation of the public
    // expected data. No runtime Cast on the reference path.
    private static NamedOnnxValue Dense(string name, TensorProto tensor)
    {
        int type = tensor.DataType;
        var shape = DenseTensorData.Inline(tensor);
        var raw = tensor.RawData.ToByteArray();
        if (raw.Length == 0 && shape.ByteCount != 0)
        {
            raw = new byte[shape.ByteCount];
            DenseTensorData.CopyTyped(tensor, 0, raw, default);
        }
        var dims = shape.Dimensions.Select(n => checked((int)n)).ToArray();
        var result = new float[TensorLayout.Elements(shape.Dimensions)];
        for (int i = 0; i < result.Length; ++i)
        {
            result[i] = type switch
            {
                1 => BitConverter.ToSingle(raw, i * 4),
                2 => raw[i],
                3 => unchecked((sbyte)raw[i]),
                10 => (float)BitConverter.ToHalf(raw, i * 2),
                17 or 18 or 19 or 20 => Float8(raw[i], type),
                24 => raw[i] == 255 ? float.NaN : MathF.ScaleB(1f, raw[i] - 127),
                21 or 22 => Lane(i, 4, type == 22),
                23 => Float4(Lane(i, 4, signed: false)),
                25 or 26 => Lane(i, 2, type == 26),
                _ => throw new NotSupportedException($"Unsupported test element {type}.")
            };
        }
        return Input(name, result, dims);

        int Lane(int index, int bits, bool signed)
        {
            int word = 1 << bits;
            int value = (raw[index * bits / 8] >> (index * bits % 8)) & (word - 1);
            return signed && value >= word / 2 ? value - word : value;
        }

        // E2M1 has one fraction bit, exponent bias 1 and no exceptional
        // exponent. Decode numerically, independently of the compiler's table.
        static float Float4(int code)
        {
            int exponent = (code >> 1) & 3;
            float fraction = (code & 1) * .5f;
            float magnitude = exponent == 0 ? fraction : MathF.ScaleB(1f + fraction, exponent - 1);
            return (code & 8) == 0 ? magnitude : -magnitude;
        }

        static float Float8(byte code, int storage)
        {
            bool fnuz = storage is 18 or 20;
            if (fnuz && code == 128 || storage == 17 && (code & 127) == 127) return float.NaN;
            int bits = storage < 19 ? 3 : 2;
            int exponent = (code & 127) >> bits, mantissa = code & ((1 << bits) - 1);
            int bias = (bits == 3 ? 7 : 15) + (fnuz ? 1 : 0);
            float sign = code < 128 ? 1 : -1;
            if (storage == 19 && exponent == 31)
                return mantissa == 0 ? sign * float.PositiveInfinity : float.NaN;
            return sign * MathF.ScaleB(mantissa + (exponent == 0 ? 0 : 1 << bits), Math.Max(exponent, 1) - bias - bits);
        }
    }
}
#endif
