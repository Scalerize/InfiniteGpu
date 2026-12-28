using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.PyTorch;

namespace InfiniteGPU.PythonBridgeTests;

internal static partial class AtenChecks
{
    private static void ExerciseMap(RegionRuntime executor, LibrarySchema schema, OperationKind kind)
    {
        bool output = schema.Inputs[^1].Out;
        bool shared = AtenOperations.HasSharedScalar(schema);
        bool vector = AtenOperations.HasScaleVector(schema);
        int count = shared ? 3 : vector ? 7 : 2 * (schema.Inputs.Length - (output ? 1 : 0));
        int[][] operands = [.. Enumerable.Range(0, schema.Inputs.Length).Select(i => new[] { 2 * i, 2 * i + 1 })];
        if (shared) operands[1] = [2];
        if (vector) operands[3] = [6];
        if (output) operands[^1] = [count, count + 1];
        if (schema.WritesState && !output) operands[0] = [count, count + 1];
        var attributes = new AtenArguments();
        AtenArgument[]? scalars = null;
        if (schema.Attributes is [{ Required: true } attr])
        {
            var value = new AtenNumber(attr.Name, kind is OperationKind.AddCMul or OperationKind.AddCDiv ? 1 : .5);
            if (attr.List) scalars = [value, value];
            else attributes = new(value);
        }
        var map = AtenOperations.ExpandMap(schema, operands, attributes, scalars);
        if (!ReferenceEquals(map.Source, schema) || AtenOperations.Kind(map.Element) != kind || map.Items.Length != 2)
            throw new InvalidDataException("Incorrect tensor-list expansion.");

        var inputs = Enumerable.Range(0, count).Select(i =>
            new FxTensor(FxElementType.Float32, shared && i == 2 ? [] : i % 2 == 0 ? [1] : [1, 1],
                BitConverter.GetBytes(.5f))).ToArray();
        if (vector) inputs[6] = new(FxElementType.Float32, [2], [.. BitConverter.GetBytes(2f), .. BitConverter.GetBytes(-3f)]);
        var steps = Enumerable.Range(0, map.Items.Length).Select(i => FxStep.MapElement(map, i)).ToArray();
        bool reduction = output && kind is OperationKind.ReduceMax or OperationKind.ReduceL2;
        if (reduction)
        {
            static FxStep Allocate(int i) => new(FxOp.Aten, i, Call: new("nansum", "", [i], new()));
            int[][] overlap = [operands[0], [0, count]];
            int[][] duplicate = [operands[0], [count, count]];
            Reject(overlap);
            Reject(duplicate);
            steps = [Allocate(0), Allocate(1), .. steps, Clone(count + 2), Clone(count + 3)];

            void Reject(int[][] assignment)
            {
                try { AtenOperations.ExpandMap(schema, assignment, attributes, scalars); }
                catch (NotSupportedException) { return; }
                throw new InvalidDataException("A mapped reduction reused or overwrote a source slot.");
            }
        }
        else if (schema.WritesState)
            steps = [Clone(0), Clone(1), .. steps, Clone(count + 2), Clone(count + 3)];
        var region = new FxRegion(0, count, steps, [count + steps.Length - 2, count + steps.Length - 1]);
        var bound = new FxBinding(region, inputs, 4096, default);
        if (reduction && bound.Program.Steps.Length != 4)
            throw new InvalidDataException("A private map allocation remained in the executed program.");
        foreach (var step in bound.Program.Steps.Skip(schema.WritesState && !reduction ? 2 : 0).Take(2))
            if (!ReferenceEquals(step.Contract?.Schema, schema)) throw new InvalidDataException("Lost the ATen map source.");
        var results = new FxRegionExecutor(executor, default, 4096).Execute(region, inputs, default);
        if (results.Count != 2) throw new InvalidDataException("Incomplete tensor-list result.");
        for (int i = 0; i < results.Count; ++i)
        {
            int[] shape = kind is OperationKind.ReduceMax or OperationKind.ReduceL2 ? [] : inputs[i].Shape;
            if (!shape.SequenceEqual(results[i].Shape)) throw new InvalidDataException("Incorrect per-element shape.");
            if (vector)
            {
                float coefficient = i == 0 ? 2f : -3f;
                float expected = .5f + coefficient * (kind == OperationKind.AddCMul ? .25f : 1f);
                if (BitConverter.ToSingle(results[i].Data) != expected)
                    throw new InvalidDataException("A mapped lane used the wrong coefficient.");
            }
            else CheckValue(kind, results[i].Data, schema.Name);
        }
    }
}
