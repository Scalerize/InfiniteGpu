#if TEST_DIRECTML
using Google.Protobuf;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Desktop.Services.Inference;
using InfiniteGPU.Desktop.Services.Partitioning;
using Microsoft.ML.OnnxRuntime;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed partial class OnnxCorpusTests
{
    [Fact]
    public void CumulativeProductAgreesWithTheNativeOpset26Kernel()
    {
        bool extended = Provider.Value == "extended-cpu";
        float[] data = [1.25f, -.75f, 0, 3.125f, -4.25f, 1, 2, -3, 5, 1.5f, 8, .25f];
        NamedOnnxValue[] feeds = [Input("data", data, 2, 3, 2)];
        foreach (bool reverse in new[] { false, true })
        foreach (bool exclusive in new[] { false, true })
        foreach (int axis in new[] { 0, -2, 2 })
        {
            var model = Model("scan");
            model.OpsetImport[0].Version = 26;
            var graph = model.Graph;
            graph.Input.Add(Tensor("data", 1, 2, 3, 2));
            graph.Output.Add(Tensor("result", 1, 2, 3, 2));
            graph.Initializer.Add(new Onnx.TensorProto { Name = "axis", DataType = 7, Int64Data = { axis } });
            var op = Op("CumProd", ["data", "axis"], "result");
            op.Attribute.Add(Flag("reverse", reverse));
            op.Attribute.Add(Flag("exclusive", exclusive));
            graph.Node.Add(op);
            var program = new OnnxGraph(model, TensorLayout.ReadInputs(feeds), new(null), default);
            var binding = Assert.IsType<RegionBinding>(RegionBinding.TryBind(program, Budget, default));
            var lowered = Assert.IsType<Onnx.ModelProto>(RegionExecutable.Build(program, binding, default));
            Assert.DoesNotContain(lowered.Graph.Node, n => n.OpType == "CumProd");
            Assert.True(lowered.OpsetImport.Single().Version <= KernelRuntimeDto.DesktopOpset);
            var actual = Inference.Run(lowered.ToByteArray(), feeds)["result"].AsTensor<float>().ToArray();
            Assert.Equal(data.Length, actual.Length);
            if (extended)
            {
                var native = Inference.Run(model.ToByteArray(), feeds)["result"].AsTensor<float>().ToArray();
                Assert.Equal(native, actual);
            }
        }
        log.WriteLine(extended ? "CumProd matches native ORT for all 12 scans." :
            "CumProd runs on the desktop ABI for all 12 scans.");

        static Onnx.AttributeProto Flag(string name, bool enabled) =>
            new() { Name = name, Type = Onnx.AttributeProto.Types.AttributeType.Int, I = enabled ? 1 : 0 };
    }

    // Run each DLL in a separate test host via INFINITEGPU_ONNX_PROVIDER. These
    // synthetic probes do not count as examples in the public ONNX corpus.
    [Theory]
    [InlineData("Cos", 11, 7)]
    [InlineData("Cos", 11, 22)]
    [InlineData("Cos", 11, 25)]
    [InlineData("Pad", 16, 21)]
    [InlineData("Pad", 16, 25)]
    public void VerifyDenseKernelRegistrationOnSelectedLibrary(string operation, int type, int version)
    {
        bool extended = Provider.Value == "extended-cpu";
        var runtime = OrtEnv.Instance().GetVersionString();
        Assert.Equal(extended ? KernelRuntimeDto.CpuVersion : KernelRuntimeDto.DesktopVersion, runtime);
        var source = DenseKernelTests.Unary(operation, type, version).ToByteArray();
        double[] angles = [0.1, -0.5, 0.125000000001, 12345.00000000001];
        BFloat16[] samples = [(BFloat16)0.25f, (BFloat16)(-2f), (BFloat16)1.5f, (BFloat16)7.75f];
        NamedOnnxValue[] data = [operation == "Cos" ? Input("data", angles, 4) : Input("data", samples, 4)];
        var stage = Assert.Single(Compiler.Compile(source, data, Budget, 1));
        var admission = new ExecutionAdmission(stage.ModelBytes, Budget, MaxTensorBytes, default);
        Assert.True(admission.RequiresExtendedCpu);
        Assert.True(admission.Verify(data, default) <= stage.EstimatedMemoryBytes);
        if (!extended)
        {
            // Validate the registration gap against the original model and CPU EP.
            var error = Assert.Throws<OnnxRuntimeException>(() => Inference.Run(source, data));
            Assert.Contains(operation, error.Message);
            log.WriteLine($"ORT {runtime}: missing {operation} kernel at opset {version} confirmed.");
            return;
        }

        var result = Inference.Run(admission.Executable, data)["result"];
        admission.VerifyOutputs([InferenceTensors.Copy(result, MaxTensorBytes)]);
        if (operation == "Cos")
        {
            var values = result.AsTensor<double>().ToArray();
            Assert.Equal(angles.Length, values.Length);
            double maximum = angles.Zip(values).Max(pair => Math.Abs(Math.Cos(pair.First) - pair.Second));
            Assert.InRange(maximum, 0d, 2e-15);
            log.WriteLine($"ORT {runtime}: {operation} opset {version}, max abs {maximum:R}.");
        }
        else
        {
            BFloat16[] padded = [default, .. samples, default, default];
            Assert.Equal(padded, result.AsTensor<BFloat16>().ToArray());
            log.WriteLine($"ORT {runtime}: {operation} opset {version}, exact BF16 values.");
        }
    }
}
#endif
