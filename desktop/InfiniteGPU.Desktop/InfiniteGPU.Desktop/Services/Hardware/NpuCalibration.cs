using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using Google.Protobuf;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Onnx;

namespace InfiniteGPU.Desktop.Services;

internal static class NpuCalibration
{
    private const int Size = ComputeCalibration.Dimension;
    private const int Count = Size * Size;

    // Static weights are important for NPUs that cannot compile two dynamic matrix operands.
    // 0.125 and its product are exactly representable in FP32, FP16 and the QDQ fixture.
    internal static byte[] Model(bool quantized)
    {
        var shape = new TensorShapeProto
        {
            Dim = { new TensorShapeProto.Types.Dimension { DimValue = Size }, new TensorShapeProto.Types.Dimension { DimValue = Size } }
        };
        var type = new TypeProto { TensorType = new TypeProto.Types.Tensor { ElemType = quantized ? 2 : 1, Shape = shape } };
        var graph = new GraphProto
        {
            Name = "npu_probe",
            Input = { new ValueInfoProto { Name = "x", Type = type } },
            Output = { new ValueInfoProto { Name = "y", Type = type } }
        };
        if (quantized)
        {
            graph.Initializer.Add(new TensorProto { Name = "scale", DataType = 1, FloatData = { 0.125f } });
            graph.Initializer.Add(new TensorProto { Name = "zero", DataType = 2, Int32Data = { 0 } });
            graph.Initializer.Add(new TensorProto
            {
                Name = "weights", DataType = 2, Dims = { Size, Size },
                RawData = ByteString.CopyFrom(Enumerable.Repeat((byte)1, Count).ToArray())
            });
            graph.Node.Add(new NodeProto { OpType = "DequantizeLinear", Input = { "x", "scale", "zero" }, Output = { "a" } });
            graph.Node.Add(new NodeProto { OpType = "DequantizeLinear", Input = { "weights", "scale", "zero" }, Output = { "b" } });
            graph.Node.Add(new NodeProto { OpType = "MatMul", Input = { "a", "b" }, Output = { "product" } });
            graph.Node.Add(new NodeProto { OpType = "QuantizeLinear", Input = { "product", "scale", "zero" }, Output = { "y" } });
        }
        else
        {
            var weights = new TensorProto { Name = "weights", DataType = 1, Dims = { Size, Size } };
            weights.FloatData.AddRange(Enumerable.Repeat(0.125f, Count));
            graph.Initializer.Add(weights);
            graph.Node.Add(new NodeProto { OpType = "MatMul", Input = { "x", "weights" }, Output = { "y" } });
        }
        return new ModelProto
        {
            IrVersion = 9, OpsetImport = { new OperatorSetIdProto { Version = 17 } }, Graph = graph
        }.ToByteArray();
    }

    internal static double? Run(InferenceSession session, bool quantized, CancellationToken ct)
    {
        var x = quantized
            ? NamedOnnxValue.CreateFromTensor("x", new DenseTensor<byte>(Enumerable.Repeat((byte)1, Count).ToArray(), [Size, Size]))
            : NamedOnnxValue.CreateFromTensor("x", new DenseTensor<float>(Enumerable.Repeat(0.125f, Count).ToArray(), [Size, Size]));
        var inputs = new[] { x };
        Span<long> durations = stackalloc long[7];
        for (int pass = -2; pass < durations.Length; ++pass)
        {
            ct.ThrowIfCancellationRequested();
            long start = Stopwatch.GetTimestamp();
            using var results = session.Run(inputs);
            var y = results.Single();
            if (quantized ? !Correct(y.AsTensor<byte>(), (byte)(Size / 8))
                          : !Correct(y.AsTensor<float>(), Size / 64f)) return null;
            if (pass >= 0) durations[pass] = Stopwatch.GetTimestamp() - start;
        }
        durations.Sort();
        long median = durations[durations.Length / 2];
        return median > 0 ? 2d * Count * Size / median * Stopwatch.Frequency / 1e9 : null;
    }

    private static bool Correct<T>(Tensor<T>? value, T expected) where T : IEquatable<T> =>
        value?.Length == Count && value.Rank == 2 && value.Dimensions[0] == Size && value.Dimensions[1] == Size &&
        value[0, 0].Equals(expected) && value[Size / 2, Size / 2].Equals(expected) && value[Size - 1, Size - 1].Equals(expected);
}
