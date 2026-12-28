using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.PythonBridgeTests;

internal static class ProductOracle
{
    internal const int Writes = 4;
    // Outer and ger each run twice. Their dedicated .out cases run in CopyOutputOracle.
    // Four affine forms run with default, scaled and ignored addends plus a second scale.
    internal const int Count = 2 * 2 + Writes * 3 * 4;

    internal static bool Includes(LibrarySchema schema) =>
        AtenOperations.Kind(schema) is >= OperationKind.OuterProduct and <= OperationKind.AddBatchSum &&
        !AtenOperations.NeedsDedicatedOutput(schema) && !ExplicitProductOracle.Includes(schema);

    internal static void Exercise(IRegionExecutor runtime, LibrarySchema schema) =>
        TensorOracle.Exercise(runtime, schema, Cases(schema));

    internal static void Run(string runtime, string model) =>
        TensorOracle.Run(runtime, model, "vector and batch product", Count, Includes, Cases);

    private static IEnumerable<TensorCase> Cases(LibrarySchema schema)
    {
        var op = AtenOperations.Kind(schema)!.Value;
        if (op == OperationKind.OuterProduct)
        {
            yield return Sample(op, 0);
            yield return Sample(op, 1);
            yield break;
        }
        for (int i = 0; i < 4; ++i) yield return Sample(op, i);
    }

    private static TensorCase Sample(OperationKind op, int trial)
    {
        bool outer = op is OperationKind.OuterProduct or OperationKind.AddOuterProduct;
        bool vector = op == OperationKind.AddMatrixVector;
        bool add = op != OperationKind.OuterProduct;
        bool sum = op == OperationKind.AddBatchSum;
        int batches = outer || vector ? 1 : 2;
        int rows = trial % 2 == 0 ? 2 : 3;
        int columns = vector ? 1 : 4;
        int width = outer ? 1 : 3;
        int[] left = outer ? [rows] : vector ? [rows, width] : [batches, rows, width];
        int[] right = outer ? [columns] : vector ? [width] : [batches, width, columns];
        int[] output = vector ? [rows] : sum || outer ? [rows, columns] : [batches, rows, columns];
        float[] x = Sequence(batches * rows * width, 3);
        float[] y = Sequence(batches * width * columns, 5);
        float[] expected = new float[(sum ? 1 : batches) * rows * columns];
        float[] bias = Sequence(expected.Length, 7);
        float alpha = !add ? 1 : trial switch { 1 => -.5f, 2 => 2, 3 => .25f, _ => 1 };
        float beta = !add ? 0 : trial switch { 1 => 3, 2 => 0, 3 => -.5f, _ => 1 };
        if (add && beta == 0)
        {
            bias[0] = float.NaN;
            bias[^1] = float.PositiveInfinity;
        }
        for (int index = 0; index < expected.Length; ++index)
        {
            int column = index % columns, row = index / columns % rows;
            int first = sum ? 0 : index / (rows * columns);
            int last = sum ? batches : first + 1;
            float value = 0;
            for (int batch = first; batch < last; ++batch)
                for (int k = 0; k < width; ++k)
                    value += x[(batch * rows + row) * width + k] * y[(batch * width + k) * columns + column];
            expected[index] = alpha * value + (beta == 0 ? 0 : beta * bias[index]);
        }
        FxTensor[] inputs = add
            ? [Float(output, bias), Float(left, x), Float(right, y)] : [Float(left, x), Float(right, y)];
        var args = !add || trial == 0 ? new AtenArguments() :
            new AtenArguments(new AtenNumber("alpha", alpha), new AtenNumber("beta", beta));
        return new(inputs, args, expected, output);

        static float[] Sequence(int length, int step) =>
            Enumerable.Range(0, length).Select(i => ((i * step + step) % 17 - 8) * .5f).ToArray();

        static FxTensor Float(int[] shape, float[] values) =>
            new(FxElementType.Float32, shape, MemoryMarshal.AsBytes(values.AsSpan()).ToArray());
    }

    internal static void RejectUnsafe()
    {
        var sample = Sample(OperationKind.AddMatrixVector, 0);
        var schema = AtenOperations.Resolve("addmv", "")!;
        Reject(sample with { Arguments = new(new AtenInteger("alpha", 0)) }, schema);
        Reject(sample with { Arguments = new(new AtenNumber("beta", double.PositiveInfinity)) }, schema);
        Reject(sample with { Inputs = [sample.Inputs[0], sample.Inputs[2], sample.Inputs[1]] }, schema);
        var destination = AtenOperations.Resolve("addmv", "out")!;
        var aliased = new FxStep(FxOp.Aten, 3, Call: new("addmv", "out", [3, 1, 2, 3], new()));
        var region = sample.Region(destination);
        Reject(sample, destination, region with { Steps = [region.Steps[0], aliased, region.Steps[2]] });
        Reject(sample, destination, region with { Outputs = [3, 5] });
        Reject(sample, AtenOperations.Resolve("addmv_", "")!, training: true);

        static void Reject(TensorCase fixture, LibrarySchema schema, FxRegion? region = null, bool training = false)
        {
            try { _ = FxBinding.ForExecution(region ?? fixture.Region(schema), fixture.Inputs, 4096, training, default); }
            catch (Exception e) when (e is NotSupportedException or InvalidDataException) { return; }
            throw new InvalidDataException("Unsafe affine product accepted.");
        }
    }
}
