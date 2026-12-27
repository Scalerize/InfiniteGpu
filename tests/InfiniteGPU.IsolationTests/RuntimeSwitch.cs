using Google.Protobuf;
using InfiniteGPU.Desktop.Services;
using InfiniteGPU.Desktop.Services.Inference;
using InfiniteGPU.Desktop.Services.Isolation;
using Microsoft.ML.OnnxRuntime;
using Onnx;

namespace InfiniteGPU.IsolationTests;

internal static partial class Program
{
    private static async Task VerifyRuntimeSwitch()
    {
        Check(InferenceProcess.HasCpuExtension, "CPU extension was not packaged or its identity changed.");
        using var pool = new InferenceWorkerPool(Settings());
        var task = Guid.NewGuid();
        var values = new[] { -0f, -2.5f, 3.75f, 4f };
        NamedOnnxValue[] feeds = [Feed("x", values, 2, 2)];
        Task<OnnxInferenceResult> Run(byte[] graph, WorkerDevice? target = null) =>
            pool.ExecuteAsync(graph, feeds, task, null, target ?? WorkerDevice.Cpu, 65536, default);

        var normal = InferenceDevices.ProbeModel();
        var modern = ModelProto.Parser.ParseFrom(normal);
        modern.OpsetImport.Single().Version = 26;
        modern.Graph.Output.Single().Type.TensorType.ElemType = 6;
        modern.Graph.Node[0] = new NodeProto
        {
            OpType = "BitCast", Input = { "x" }, Output = { "y" },
            Attribute = { new AttributeProto { Name = "to", Type = AttributeProto.Types.AttributeType.Int, I = 6 } }
        };
        var cast = modern.ToByteArray();
        var baseline = await Run(normal);
        Check(baseline.Device == "cpu", "Initial device changed.");
        int? first = pool.ActiveId;
        for (int i = 0; i < 2; i++)
        {
            var result = await Run(cast);
            Check(result.Device == "cpu" && ((int[])result.Outputs.Single().Data!)
                .SequenceEqual(values.Select(BitConverter.SingleToInt32Bits)), "BitCast changed the bit pattern.");
        }
        Check(pool.Starts == 2 && pool.ActiveId != first && pool.Reuses == 1, "Invalid extended CPU reuse.");
        modern.Graph.Output.Single().Type.TensorType.ElemType = 1;
        modern.Graph.Initializer.Add(new TensorProto { Name = "axis", DataType = 7, Int64Data = { 1 } });
        modern.Graph.Node[0] = new NodeProto { OpType = "CumProd", Input = { "x", "axis" }, Output = { "y" } };
        var product = await Run(modern.ToByteArray());
        Check(pool.Starts == 2 && ((float[])product.Outputs.Single().Data!).SequenceEqual([-0f, 0f, 3.75f, 15f]),
            "Extended CPU replacement failed.");
        var back = await Run(normal);
        Check(pool.Starts == 3 && ((float[])baseline.Outputs.Single().Data!).SequenceEqual((float[])back.Outputs.Single().Data!),
            "Default provider was not restored.");
        var requested = new WorkerDevice(DeviceKind.Gpu, true, Index: 0, Luid: 1, Vendor: 0x10de);
        await Reject<NotSupportedException>(() => Run(cast, requested));
        Check(pool.ActiveId == null, "CPU extension was retained after an incompatible reservation.");
        var optional = await Run(cast, requested with { Required = false });
        Check(optional.Device == "cpu", "CPU work claimed an optional accelerator.");
        Console.WriteLine("PASS isolated opset 26, bit pattern, cumulative product, ABI replacement, reuse and required device.");
    }
}
