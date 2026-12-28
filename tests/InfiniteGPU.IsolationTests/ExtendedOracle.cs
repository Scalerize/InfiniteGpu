using System.Runtime.InteropServices;
using Google.Protobuf;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Desktop.Services.Isolation;
using Microsoft.ML.OnnxRuntime;
using Onnx;
using Attr = Onnx.AttributeProto.Types.AttributeType;

namespace InfiniteGPU.IsolationTests;

internal static partial class Program
{
    // Dedicated test process only. The production worker always applies portable lowerings.
    // Instead pass these fixed synthetic fixtures directly to the pinned CPU ABI once.
    private static void VerifyExtendedOracle()
    {
        using var image = CpuRuntimeImage.OpenVerified(InferenceProcess.StartInfo().WorkingDirectory);
        OrtEnv.DisableDllImportResolver = true;
        var library = NativeLibrary.Load(image.Name);
        NativeLibrary.SetDllImportResolver(typeof(OrtEnv).Assembly, (name, _, _) =>
            name == "onnxruntime" ? library : IntPtr.Zero);
        var ort = OrtEnv.Instance();
        ort.DisableTelemetryEvents();
        Check(ort.GetVersionString() == KernelRuntimeDto.CpuVersion, "Unexpected oracle ABI.");
        using var options = new SessionOptions { IntraOpNumThreads = 1, InterOpNumThreads = 1 };
        var scatter = new NodeProto
        {
            OpType = "TensorScatter", Input = { "cache", "update", "starts" }, Output = { "result" },
            Attribute = { new AttributeProto { Name = "mode", Type = Attr.String, S = ByteString.CopyFromUtf8("circular") } }
        };
        Run(24, scatter, [Port("cache", 1, 2, 3, 1), Port("update", 1, 2, 2, 1), Port("starts", 7, 2)],
            [Feed("cache", new float[] { -1, -2, -3, -4, -5, -6 }, 2, 3, 1),
             Feed("update", new float[] { 1, 2, 3, 4 }, 2, 2, 1), Feed("starts", new long[] { 1, 2 }, 2)],
            Port("result", 1, 2, 3, 1), [-1, 1, 2, 4, -5, 3]);

        foreach (int opset in new[] { 19, 22 })
        {
            var conv = new NodeProto
            {
                OpType = "DeformConv", Input = { "x", "w", "delta", "b", "mask" }, Output = { "result" }
            };
            Run(opset, conv,
                [Port("x", 1, 1, 1, 2, 2), Port("w", 1, 1, 1, 1, 1), Port("delta", 1, 1, 2, 2, 2),
                 Port("b", 1, 1), Port("mask", 1, 1, 1, 2, 2)],
                [Feed("x", new float[] { 1, 2, 3, 4 }, 1, 1, 2, 2), Feed("w", new float[] { 2 }, 1, 1, 1, 1),
                 Feed("delta", new float[] { .5f, 0, 0, 0, 0, 0, .5f, 0 }, 1, 2, 2, 2),
                 Feed("b", new float[] { .25f }, 1), Feed("mask", new float[] { .5f, 1, 1, .25f }, 1, 1, 2, 2)],
                Port("result", 1, 1, 1, 2, 2), [2.25f, 4.25f, 7.25f, 2.25f]);
        }

        static ValueInfoProto Port(string name, int type, params long[] shape)
        {
            var tensor = new TypeProto.Types.Tensor { ElemType = type, Shape = new TensorShapeProto() };
            foreach (long n in shape) tensor.Shape.Dim.Add(new TensorShapeProto.Types.Dimension { DimValue = n });
            return new ValueInfoProto { Name = name, Type = new TypeProto { TensorType = tensor } };
        }

        void Run(int opset, NodeProto node, ValueInfoProto[] ports, NamedOnnxValue[] data,
            ValueInfoProto output, float[] expected)
        {
            var model = new ModelProto
            {
                IrVersion = 10, OpsetImport = { new OperatorSetIdProto { Version = opset } },
                Graph = new GraphProto { Name = "oracle", Input = { ports }, Node = { node }, Output = { output } }
            };
            using var session = new InferenceSession(model.ToByteArray(), options);
            using var result = session.Run(data);
            var actual = result.Single().AsTensor<float>();
            Check(actual.Dimensions.ToArray().Select(i => (long)i).SequenceEqual(
                output.Type.TensorType.Shape.Dim.Select(d => d.DimValue)), "Oracle shape mismatch.");
            Check(actual.ToArray().SequenceEqual(expected), "Oracle values mismatch.");
            Console.WriteLine($"PASS raw ORT {ort.GetVersionString()} {node.OpType}@{opset}, {expected.Length} values.");
        }
    }
}
