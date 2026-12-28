namespace InfiniteGPU.Formats.Onnx.Graph;

/// <summary>The graph planner reserves the same IGT1 header that the runtime encodes.</summary>
internal static class TensorWire
{
    internal static int HeaderBytes(int rank) => checked(8 + sizeof(int) * rank);
    internal static InvalidDataException Oversize() => new("Invalid tensor shape or configured tensor limit exceeded.");
}
