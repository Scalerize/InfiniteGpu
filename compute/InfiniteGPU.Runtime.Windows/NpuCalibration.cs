using System;
using System.Threading;
using Google.Protobuf;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime.Admission;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Onnx;

namespace InfiniteGPU.Desktop.Services;

internal static class NpuCalibration
{
    private const int Size = ComputeCalibration.Dimension;
    private const int Count = Size * Size;
    private const int Period = 8;
    private const float Scale = 0.125f;

    // Integer codes are 1 or 2. At 384 terms the largest dot product is 1536, exactly
    // representable even by FP16. Each eight-term block repeats 48 times, so rescaling
    // by 1/8 for UINT8 has neither rounding nor saturation. The two samples deliberately
    // produce different, non-uniform rows and columns. Keep one period of reference rows.
    private static readonly float[][] Floating = [Reference(0, Float), Reference(1, Float)];
    private static readonly byte[][] Quantized = [Reference(0, Byte), Reference(1, Byte)];

    private static float Float(int dot) => dot * Scale * Scale;
    private static byte Byte(int dot) => checked((byte)(dot * Scale));
    private static int WeightCode(int k, int column) => (k * 3 + column) % Period < 3 ? 2 : 1;
    private static int InputCode(int row, int k, int sample) =>
        (row * 3 + k + sample * 2) % Period < 2 + sample ? 2 : 1;

    private static T[] Reference<T>(int sample, Func<int, T> convert)
    {
        var rows = new T[Period * Size];
        for (int row = 0; row < Period; row++)
        for (int column = 0; column < Size; column++)
        {
            int dot = 0;
            for (int k = 0; k < Period; k++)
                dot += InputCode(row, k, sample) * WeightCode(k, column);
            rows[row * Size + column] = convert(dot * (Size / Period));
        }
        return rows;
    }

    // Static weights are important for NPUs that cannot compile two dynamic matrix operands.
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
            graph.Initializer.Add(new TensorProto { Name = "scale", DataType = 1, FloatData = { Scale } });
            graph.Initializer.Add(new TensorProto { Name = "zero", DataType = 2, Int32Data = { 0 } });
            var values = new byte[Count];
            for (int i = 0; i < Count; ++i) values[i] = (byte)WeightCode(i / Size, i % Size);
            graph.Initializer.Add(new TensorProto
            {
                Name = "weights", DataType = 2, Dims = { Size, Size }, RawData = ByteString.CopyFrom(values)
            });
            graph.Node.Add(new NodeProto { OpType = "DequantizeLinear", Input = { "x", "scale", "zero" }, Output = { "a" } });
            graph.Node.Add(new NodeProto { OpType = "DequantizeLinear", Input = { "weights", "scale", "zero" }, Output = { "b" } });
            graph.Node.Add(new NodeProto { OpType = "MatMul", Input = { "a", "b" }, Output = { "product" } });
            graph.Node.Add(new NodeProto { OpType = "QuantizeLinear", Input = { "product", "scale", "zero" }, Output = { "y" } });
        }
        else
        {
            var weights = new TensorProto { Name = "weights", DataType = 1, Dims = { Size, Size } };
            weights.FloatData.Capacity = Count;
            for (int i = 0; i < Count; ++i) weights.FloatData.Add(WeightCode(i / Size, i % Size) * Scale);
            graph.Initializer.Add(weights);
            graph.Node.Add(new NodeProto { OpType = "MatMul", Input = { "x", "weights" }, Output = { "y" } });
        }
        return new ModelProto
        {
            IrVersion = 9, OpsetImport = { new OperatorSetIdProto { Version = 17 } }, Graph = graph
        }.ToByteArray();
    }

    internal static NamedOnnxValue Input(bool quantized, int sample)
    {
        if (sample is not (0 or 1)) throw new ArgumentOutOfRangeException(nameof(sample));
        if (quantized)
        {
            var data = new byte[Count];
            for (int i = 0; i < data.Length; ++i) data[i] = (byte)InputCode(i / Size, i % Size, sample);
            return NamedOnnxValue.CreateFromTensor("x", new DenseTensor<byte>(data, [Size, Size]));
        }
        var values = new float[Count];
        for (int i = 0; i < values.Length; ++i) values[i] = InputCode(i / Size, i % Size, sample) * Scale;
        return NamedOnnxValue.CreateFromTensor("x", new DenseTensor<float>(values, [Size, Size]));
    }

    internal static double? Run(InferenceSession session, bool quantized, CancellationToken ct)
    {
        NamedOnnxValue[][] inputs = [[Input(quantized, 0)], [Input(quantized, 1)]];
        int sample = 0;
        return MatrixCalibration.Measure(() =>
        {
            using var results = session.Run(inputs[sample]);
            if (results.Count != 1 || !Correct(results.Single(), quantized, sample)) return false;
            sample ^= 1;
            return true;
        }, ct);
    }

    internal static bool Correct(NamedOnnxValue output, bool quantized, int sample) =>
        sample is 0 or 1 && output.Name == "y" && (quantized
            ? output.Value is DenseTensor<byte> { IsReversedStride: false, Dimensions: [Size, Size] } bytes &&
                Matches(bytes.Buffer.Span, Quantized[sample])
            : output.Value is DenseTensor<float> { IsReversedStride: false, Dimensions: [Size, Size] } values &&
                Matches(values.Buffer.Span, Floating[sample]));

    internal static bool Correct(OnnxInferenceOutput output, bool quantized, int sample) =>
        sample is 0 or 1 && output is { Name: "y", Dimensions: [Size, Size] } && (quantized
            ? output is { ElementType: "uint8", Data: byte[] bytes } && Matches(bytes, Quantized[sample])
            : output is { ElementType: "float32", Data: float[] values } && Matches(values, Floating[sample]));

    private static bool Matches<T>(ReadOnlySpan<T> data, T[] expected) where T : IEquatable<T>
    {
        if (data.Length != Count) return false;
        while (!data.IsEmpty)
        {
            if (!data.StartsWith(expected)) return false;
            data = data[expected.Length..];
        }
        return true;
    }
}
