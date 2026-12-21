using System.Runtime.InteropServices;
using Google.Protobuf;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Onnx;

namespace InfiniteGPU.AmdTests;

internal static class SyntheticBlock
{
    internal const int Rows = 512;
    internal const int Width = 384;
    internal const int Hidden = 1536;

    // Deterministic dyadic inputs and weights. No checkpoint, tokenizer or user content.
    internal static NamedOnnxValue[] Inputs() =>
        [NamedOnnxValue.CreateFromTensor("x", new DenseTensor<float>(Values(Rows * Width, 1, 16), [Rows, Width]))];

    internal static byte[] Model()
    {
        var dims = new TensorShapeProto
        {
            Dim = { new TensorShapeProto.Types.Dimension { DimValue = Rows }, new TensorShapeProto.Types.Dimension { DimValue = Width } }
        };
        var type = new TypeProto { TensorType = new TypeProto.Types.Tensor { ElemType = 1, Shape = dims } };
        return new ModelProto
        {
            IrVersion = 9,
            OpsetImport = { new OperatorSetIdProto { Version = 17 } },
            Graph = new GraphProto
            {
                Name = "synthetic_residual_ffn",
                Input = { new ValueInfoProto { Name = "x", Type = type } },
                Output = { new ValueInfoProto { Name = "y", Type = type } },
                Initializer = { Weight("up", Width, Hidden, 2), Weight("down", Hidden, Width, 3) },
                Node =
                {
                    new NodeProto { Name = "ExpandProjection", OpType = "MatMul", Input = { "x", "up" }, Output = { "u" } },
                    new NodeProto { Name = "Activation", OpType = "Relu", Input = { "u" }, Output = { "a" } },
                    new NodeProto { Name = "ReduceProjection", OpType = "MatMul", Input = { "a", "down" }, Output = { "d" } },
                    new NodeProto { Name = "Residual", OpType = "Add", Input = { "d", "x" }, Output = { "y" } }
                }
            }
        }.ToByteArray();
    }

    private static TensorProto Weight(string name, int rows, int columns, uint seed) => new()
    {
        Name = name, DataType = 1, Dims = { rows, columns },
        RawData = ByteString.CopyFrom(MemoryMarshal.AsBytes(Values(rows * columns, seed, 128).AsSpan()))
    };

    private static float[] Values(int size, uint seed, int divisor)
    {
        var values = new float[size];
        for (int i = 0; i < size; i++)
        {
            seed = unchecked(seed * 1664525u + 1013904223u);
            values[i] = ((int)(seed >> 29) - 3.5f) / divisor;
        }
        return values;
    }
}
