using System;
using System.Linq;
using Google.Protobuf;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Onnx;

namespace InfiniteGPU.Desktop.Services.Inference;

/// <summary>Explicit CPU or DirectML sessions. A detected adapter alone is never evidence of GPU work.</summary>
internal static class InferenceDevices
{
    private const string DirectMl = "DmlExecutionProvider";

    internal static InferenceSession CreateCpu(byte[] model)
        => CreateCpu(model, 2);

    internal static InferenceSession CreateCpu(byte[] model, int threads)
    {
        using var options = new SessionOptions { LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR,
            IntraOpNumThreads = threads, InterOpNumThreads = 1 };
        return new InferenceSession(model, options);
    }

    // Accelerator I/O alone does not establish where ORT assigned intermediate nodes.
    // A strict reservation must reject CPU partitions at session creation.
    internal static void ApplyPlacementPolicy(SessionOptions options, bool strict)
    {
        if (strict) options.AddSessionConfigEntry("session.disable_cpu_ep_fallback", "1");
    }

    internal static InferenceSession CreateGpu(byte[] model, int adapter, bool strict, int threads = 2)
    {
        using var options = new SessionOptions
        {
            LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR,
            IntraOpNumThreads = threads, InterOpNumThreads = 1,
            EnableMemoryPattern = false,
            ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL
        };
        ApplyPlacementPolicy(options, strict);
        options.AppendExecutionProvider_DML(adapter);
        return new InferenceSession(model, options);
    }

    internal static bool IsDeviceError(Exception error) => error is OnnxRuntimeException or DllNotFoundException or
        EntryPointNotFoundException or BadImageFormatException or NotSupportedException;

    // Some nodes (notably shape operations) can execute on CPU in a DML session.
    // Bill it as GPU only when an input is assigned to an actual GPU and a graph
    // output is produced in DML memory. Unknown/mixed placement errs towards CPU.
    internal static bool HasGpuPlacement(InferenceSession session, uint? expectedVendor = null)
    {
        try
        {
            bool gpuInput = session.GetEpDeviceForInputs().Any(device =>
                device is not null && DirectMl.Equals(device.EpName, StringComparison.OrdinalIgnoreCase) &&
                device.HardwareDevice is { Type: OrtHardwareDeviceType.GPU, VendorId: not (0 or 0x1414) } gpu &&
                (!expectedVendor.HasValue || expectedVendor.Value == gpu.VendorId));
            if (!gpuInput) return false;
            using var memory = session.GetMemoryInfosForOutputs();
            return memory.Any(output => output.Name.Equals("DML", StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception error) when (IsDeviceError(error)) { return false; }
    }

    internal static bool Probe(int adapter)
    {
        if (adapter < 0 || !OperatingSystem.IsWindows()) return false;
        try
        {
            if (!OrtEnv.Instance().GetAvailableProviders().Contains(DirectMl, StringComparer.OrdinalIgnoreCase)) return false;
            using var session = CreateGpu(ProbeModel(), adapter, strict: true);
            if (!HasGpuPlacement(session)) return false;
            var input = new DenseTensor<float>(new float[] { 1, 2, 3, 4 }, [2, 2]);
            using var result = session.Run(new[] { NamedOnnxValue.CreateFromTensor("x", input) });
            var y = result.Single().AsTensor<float>();
            return y is not null && y[0, 0] == 7 && y[0, 1] == 10 && y[1, 0] == 15 && y[1, 1] == 22;
        }
        catch (Exception error) when (IsDeviceError(error)) { return false; }
    }

    internal static byte[] ProbeModel(int dimension = 2)
    {
        var shape = new TensorShapeProto
        {
            Dim = { new TensorShapeProto.Types.Dimension { DimValue = dimension }, new TensorShapeProto.Types.Dimension { DimValue = dimension } }
        };
        var type = new TypeProto { TensorType = new TypeProto.Types.Tensor { ElemType = 1, Shape = shape } };
        return new ModelProto
        {
            IrVersion = 9,
            OpsetImport = { new OperatorSetIdProto { Version = 17 } },
            Graph = new GraphProto
            {
                Name = "adapter_probe",
                Input = { new ValueInfoProto { Name = "x", Type = type } },
                Output = { new ValueInfoProto { Name = "y", Type = type } },
                Node = { new NodeProto { OpType = "MatMul", Input = { "x", "x" }, Output = { "y" } } }
            }
        }.ToByteArray();
    }
}
