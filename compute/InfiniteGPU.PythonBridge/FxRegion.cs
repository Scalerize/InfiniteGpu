namespace InfiniteGPU.PythonBridge;

/// <summary>Pure operations currently understood at the FX boundary. Reductions cover every axis.</summary>
public enum FxOp { Sum, Greater, Multiply, Sin, Square, Mean }
public enum FxElementType { Float32, Bool }

/// <summary>Dense, row-major CPU payload. Scalars have shape [].</summary>
public sealed record FxTensor(FxElementType Type, int[] Shape, byte[] Data)
{
    internal const int MaximumBytes = 32 << 20;

    internal static int ByteCount(FxElementType type, ReadOnlySpan<int> shape)
    {
        int size = type switch
        {
            FxElementType.Float32 => sizeof(float),
            FxElementType.Bool => 1,
            _ => throw new InvalidDataException("Unsupported FX element type.")
        };
        if (shape.Length > 8) throw new InvalidDataException("Invalid FX tensor rank.");
        foreach (int axis in shape)
        {
            if (axis < 1 || axis > MaximumBytes / size)
                throw new InvalidDataException("Invalid FX tensor dimensions.");
            size *= axis;
        }
        return size;
    }

    internal void Validate()
    {
        if (Data.Length != ByteCount(Type, Shape) || Type == FxElementType.Bool && Data.AsSpan().ContainsAnyExcept((byte)0, (byte)1))
            throw new InvalidDataException("Invalid FX tensor payload.");
    }
}

public sealed record FxStep(FxOp Op, int Input, int? Other = null, float? Scalar = null);

/// <summary>Slots 0..InputCount-1 hold runtime inputs. Step i produces slot InputCount+i.</summary>
public sealed record FxRegion(int Id, int InputCount, IReadOnlyList<FxStep> Steps, IReadOnlyList<int> Outputs);

/// <summary>Invoked synchronously with real tensors only, outside the interpreter lock.</summary>
public interface IFxExecutor
{
    IReadOnlyList<FxTensor> Execute(FxRegion region, IReadOnlyList<FxTensor> inputs, CancellationToken ct);
}
