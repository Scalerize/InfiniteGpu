using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Formats.HuggingFace;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using Microsoft.ML.OnnxRuntime;
using Onnx;
using Xunit;
using Xunit.Abstractions;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class ConvolutionPlacementTests(ITestOutputHelper log)
{
    private const int Budget = 8 << 20;
    private static TensorSpec F(params long[] shape) => new(ScalarType.Float32, shape);
    private static byte[] Bytes(float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();

    [Fact]
    public void NormalizedGraphsAndMeasuredRoutesAgreeAcrossSourcesAndConcreteShapes()
    {
        var hardware = new List<RegionHardware> { new(OrtRegionBackend.Cpu(1), Budget) };
        if (OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable("INFINITEGPU_TEST_DML_ADAPTER") is { } adapter)
            hardware.Add(new(OrtRegionBackend.DirectML(int.Parse(adapter, CultureInfo.InvariantCulture)), Budget));
        // Opt in only after the host has verified FP32 on this provider. INT8 evidence does not suffice.
        if (Environment.GetEnvironmentVariable("INFINITEGPU_TEST_NPU_PROVIDER") is { } provider)
        {
            var device = OrtEnv.Instance().GetEpDevices().Single(d =>
                d.EpName == provider && d.HardwareDevice.Type == OrtHardwareDeviceType.NPU);
            hardware.Add(new(OrtRegionBackend.Npu(device), Budget));
        }

        var automatic = new ExecutionPolicy(null, true);
        var sample = Imports(1, 4, 5, bias: true, same: false).First().Graph;
        var calibration = RegionCalibration.Measure(hardware, automatic, default, sample);
        Assert.Equal(hardware.Count * 4, calibration.Measurements.Length);
        foreach (var probe in calibration.Measurements)
        {
            log.WriteLine(probe.ToString());
            Assert.True(probe.Supported, probe.ToString());
        }
        var planner = calibration.CreatePlanner();
        var (sampleData, _) = Reference(1, 4, 5, bias: true, same: false);
        foreach (var target in new[] { Processor.Gpu, Processor.Npu })
        {
            Assert.Throws<NotSupportedException>(() => planner.Execute(sample, sampleData, new(target, false), default));
            if (hardware.Any(h => h.Backend.Target.Processor == target)) continue;
            Assert.Throws<NotSupportedException>(() => planner.Execute(sample, sampleData, new(target, true), default));
            log.WriteLine("No configured FP32 {0} target. Strict Conv + Relu refused without CPU fallback.", target);
        }
        var policies = hardware.Select(h => new ExecutionPolicy(h.Backend.Target.Processor, true)).Append(automatic);
        foreach (var (batch, height, width, bias, same) in new[]
                 { (1, 4, 5, false, false), (2, 5, 7, false, false), (2, 5, 7, true, false), (1, 4, 5, true, true) })
        {
            var imports = Imports(batch, height, width, bias, same).ToArray();
            Assert.Equal(same ? 2 : 3, imports.Length);
            var (data, expected) = Reference(batch, height, width, bias, same);
            var activated = expected.Select(value => Math.Max(0, value)).ToArray();
            var model = RegionModel.Compile(imports[0].Graph, default);
            log.WriteLine("NCHW {0}x4x{1}x{2}, groups=2, bias={3}, asymmetric={4}, model SHA256 {5}",
                batch, height, width, bias, same, Convert.ToHexString(SHA256.HashData(model)));
            foreach (var policy in policies)
            {
                RegionPlacement[]? baseline = null;
                foreach (var (source, graph) in imports)
                {
                    Assert.Equal(model, RegionModel.Compile(graph, default));
                    var result = planner.Execute(graph, data, policy, default);
                    Assert.Empty(result.Unavailable);
                    Assert.Equal(2, result.Tensors.Length);
                    Assert.Equal(expected, MemoryMarshal.Cast<byte, float>(result.Tensors[0]).ToArray());
                    Assert.Equal(activated, MemoryMarshal.Cast<byte, float>(result.Tensors[1]).ToArray());
                    Assert.Equal(2, result.Placements.Sum(p => p.StepCount));
                    if (policy.Required is { } required)
                        Assert.All(result.Placements, p => Assert.Equal(required, p.Target.Processor));
                    var route = result.Placements.Select(p => p with { Elapsed = default }).ToArray();
                    baseline ??= route;
                    Assert.Equal(baseline, route);
                    log.WriteLine("{0} {1}: {2} FP32 values, {3}", source, policy.Required?.ToString() ?? "Auto",
                        2 * expected.Length, string.Join(" + ", result.Placements.Select(p =>
                            $"{p.Target.Provider}[{p.Target.Index}] {p.FirstStep}/{p.StepCount} {p.InputBytes}->{p.OutputBytes} bytes {p.Elapsed.Ticks} ticks")));
                }
            }
        }
    }

    internal static IEnumerable<(string Source, Region Graph)> Imports(int n, int h, int w, bool bias, bool same)
    {
        var input = F(n, 4, h, w);
        var filter = F(4, 2, 2, 3);
        TensorSpec[] values = bias ? [input, filter, F(4)] : [input, filter];
        long[] stride = [1, same ? 1 : 2], dilation = [same ? 1 : 2, 1];
        long[] pads = same ? [0, 1, 1, 1] : [1, 0, 1, 0];
        Region Build(PortableOperation? operation, PortableOperation? activation)
        {
            var convolution = Assert.IsType<Convolution>(operation);
            var relu = Assert.IsType<TensorOperation>(activation);
            Assert.Equal(OperationKind.Relu, relu.Kind);
            Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(convolution,
                bias ? [input, F(4, 3, 2, 3), F(4)] : [input, F(4, 3, 2, 3)]));
            if (bias) Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(convolution, [input, filter, F(3)]));
            var graph = new Region(values,
                [new(convolution, bias ? [0, 1, 2] : [0, 1]), new(relu, [values.Length])],
                [values.Length, values.Length + 1], Budget);
            Assert.True(F(n, 4, h, same ? w : (w - 1) / 2).Matches(graph.Values[^1]));
            return graph;
        }

        static AttributeProto Ints(string name, long[] ints) =>
            new() { Name = name, Type = AttributeProto.Types.AttributeType.Ints, Ints = { ints } };
        var node = new NodeProto { OpType = "Conv", Input = { "x", "w" }, Output = { "y" },
            Attribute = { Ints("pads", pads), Ints("strides", stride), Ints("dilations", dilation),
                new AttributeProto { Name = "group", Type = AttributeProto.Types.AttributeType.Int, I = 2 } } };
        if (bias) node.Input.Add("b");
        var activation = new NodeProto { OpType = "Relu", Input = { "y" }, Output = { "z" } };
        yield return ("ONNX", Build(OnnxOperations.Normalize(node, 18, 4), OnnxOperations.Normalize(activation, 18, 4)));
        var schema = AtenOperations.Resolve("conv2d", same ? "padding" : "")!;
        var args = new AtenArguments(new AtenInteger("groups", 2), new AtenIntegers("stride", stride),
            new AtenIntegers("dilation", dilation), same ? new AtenText("padding", "same") : new AtenIntegers("padding", [1, 0]));
        var op = AtenOperations.Bind(schema, values, args);
        yield return ("ATen", Build(op, AtenOperations.Bind(AtenOperations.Resolve("relu", "")!,
            [RegionShapes.Infer(op, values)], new())));
        // The native image descriptor has one symmetric pad per spatial axis.
        if (same) yield break;
        var dimensions = new ImageDimensions(4, h, (w - 1) / 2);
        var layer = new ImageLayer(ImageOperation.Convolution, "block", dimensions,
            Kernel: new("block", KernelLayout.OutputInputSpatial, bias), Groups: 2,
            Stride: new(1, 2), Padding: new(1, 0), Dilation: new(2, 1));
        yield return ("Hub", Build(ImageOperations.Normalize(layer),
            ImageOperations.Normalize(new(ImageOperation.Activation, "relu", dimensions, Activation: "relu"))));
    }

    // Independent grouped cross-correlation with small integer values, exact in FP32.
    internal static (byte[][] Inputs, float[] Output) Reference(int n, int h, int w, bool bias, bool same)
    {
        float[] x = [.. Enumerable.Range(0, n * 4 * h * w).Select(i => (float)(i % 13 - 6))];
        float[] filters = [.. Enumerable.Range(0, 4 * 2 * 2 * 3).Select(i => (float)(i % 5 - 2))];
        float[] offset = [-1, 2, -3, 4];
        int width = same ? w : (w - 1) / 2;
        var output = new float[n * 4 * h * width];
        for (int batch = 0; batch < n; batch++)
        for (int channel = 0; channel < 4; channel++)
        for (int y = 0; y < h; y++)
        for (int z = 0; z < width; z++)
        {
            float sum = bias ? offset[channel] : 0;
            for (int c = 0; c < 2; c++)
            for (int ky = 0; ky < 2; ky++)
            for (int kx = 0; kx < 3; kx++)
            {
                int iy = same ? y + ky : y + 2 * ky - 1;
                int ix = same ? z + kx - 1 : 2 * z + kx;
                if ((uint)iy >= h || (uint)ix >= w) continue;
                int plane = batch * 4 + channel / 2 * 2 + c;
                sum += x[(plane * h + iy) * w + ix] * filters[((channel * 2 + c) * 2 + ky) * 3 + kx];
            }
            output[((batch * 4 + channel) * h + y) * width + z] = sum;
        }
        return (bias ? [Bytes(x), Bytes(filters), Bytes(offset)] : [Bytes(x), Bytes(filters)], output);
    }
}
