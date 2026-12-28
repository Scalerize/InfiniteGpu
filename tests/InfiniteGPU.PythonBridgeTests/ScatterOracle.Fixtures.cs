using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;

namespace InfiniteGPU.PythonBridgeTests;

internal static partial class ScatterOracle
{
    private static TensorCase Sample(LibrarySchema schema, bool leading)
    {
        var pure = schema.WritesState ? AtenOperations.FunctionalEquivalent(schema)! : schema;
        bool vector = pure.Name.StartsWith("index_", StringComparison.Ordinal);
        bool scalar = pure.Name == "index_fill" || pure.Overload is "value" or "value_reduce";
        bool combines = pure.Name is "index_add" or "scatter_add" or "index_reduce" or "scatter_reduce" ||
            pure.Overload is "reduce" or "value_reduce";
        bool multiply = pure.Name == "index_reduce" || leading && (pure.Name is "scatter_reduce" or "scatter");
        long[] indices = vector
            ? [pure.Name == "index_fill" ? -1 : 3, 0, combines ? 3 : 2]
            : leading ? [2, 1, 0, 3, combines ? 2 : 1, 2] : [3, 0, combines ? 3 : 2, 1, 3, 0];
        int[] shape = leading ? [4, 2] : [2, 4];
        int[] updateShape = leading ? [3, 2] : [2, 3];
        float[] original = [2, 3, 5, 7, 11, 13, 17, 19];
        float[] updates = [-2, .5f, 1.5f, 2, -2, .25f];
        float[] result = [.. original];
        for (int i = 0; i < updates.Length; ++i)
        {
            int j = (int)indices[vector ? leading ? i / 2 : i % 3 : i];
            if (j < 0) j += 4;
            int target = leading ? j * 2 + i % 2 : i / 3 * 4 + j;
            float value = scalar ? -3 : updates[i];
            result[target] = !combines ? value : multiply ? result[target] * value : result[target] + value;
        }
        var tensors = new List<FxTensor>
        {
            Float(shape, original),
            new(FxElementType.Int64, vector ? [3] : updateShape, MemoryMarshal.AsBytes(indices.AsSpan()).ToArray())
        };
        if (pure.Inputs.Length == 3)
            tensors.Add(scalar ? Float([], [-3]) : Float(updateShape, updates));
        var arguments = new List<AtenArgument> { new AtenInteger("dim", leading ? 0 : -1) };
        foreach (var attribute in pure.Attributes)
            switch (attribute.Name)
            {
                case "value": arguments.Add(new AtenInteger("value", -3)); break;
                case "alpha" when leading: arguments.Add(new AtenInteger("alpha", 1)); break;
                case "include_self" when leading: arguments.Add(new AtenFlag("include_self", true)); break;
                case "reduce":
                    string reduction = pure.Name == "scatter" ? multiply ? "multiply" : "add" : multiply ? "prod" : "sum";
                    arguments.Add(new AtenText("reduce", reduction));
                    break;
            }
        return new([.. tensors], new([.. arguments]), result);
    }

    private static FxTensor Float(int[] shape, float[] data) =>
        new(FxElementType.Float32, shape, MemoryMarshal.AsBytes(data.AsSpan()).ToArray());
}
