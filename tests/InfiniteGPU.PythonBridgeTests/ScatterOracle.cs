using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.PythonBridgeTests;

internal static partial class ScatterOracle
{
    internal const int Families = 11;
    internal const int Count = Families * 3 * 2;

    internal static void Exercise(IRegionExecutor runtime, LibrarySchema schema) =>
        TensorOracle.Exercise(runtime, schema, Cases(schema));

    internal static void Run(string runtime, string model) =>
        TensorOracle.Run(runtime, model, "scatter and indexed update", Count,
            schema => AtenOperations.Kind(schema) == OperationKind.ScatterElements, Cases);

    private static IEnumerable<TensorCase> Cases(LibrarySchema schema) =>
        [Sample(schema, false), Sample(schema, true)];
}
