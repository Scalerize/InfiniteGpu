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
