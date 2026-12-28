using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.PyTorch;
using static InfiniteGPU.TestHost.DelegationFixture;

namespace InfiniteGPU.PythonBridgeTests;

internal static class DenseAllocationOracle
{
    internal const int Outputs = 6;
    internal const int Count = 2 * Outputs;

    private static (FxRegion Program, FxTensor Input) Case(LibrarySchema schema)
    {
        float[] numbers = [float.NegativeZero, float.PositiveInfinity, -2f, 3f, 1f, 6f];
        var input = new FxTensor(FxElementType.Float32, [2,3], MemoryMarshal.AsBytes(numbers.AsSpan()).ToArray());
        var steps = new List<FxStep>();
        void Add(string name, string overload, int[] slots, params AtenArgument[] args) =>
            steps.Add(new(FxOp.Aten, slots.FirstOrDefault(-1), Call: new(name, overload, slots, new(args))));
        var operands = new List<int>();
        if (schema.Name is "empty_like" or "new_empty" or "new_empty_strided") operands.Add(0);
        if (schema.WritesState)
        {
            Add("clone", "", [0]);
            operands.Add(1);
        }
        var shape = new AtenIntegers("size", [2,3]);
        AtenArgument[] settings = schema.Name switch
        {
            "empty_like" => [],
            "empty_permuted" => [shape, new AtenIntegers("physical_layout", [0,1])],
            "empty_strided" or "new_empty_strided" => [shape, new AtenIntegers("stride", [3,1])],
            _ => [shape]
        };
        Add(schema.Name, schema.Overload, [.. operands], settings);
        Add("clone", "out", [0, steps.Count]);
        Add("clone", "", [steps.Count]);
        return (new(0, 1, steps, [steps.Count]), input);
    }

    private static bool Equal(FxTensor x, FxTensor y) => x.Type == y.Type && x.Shape.AsSpan().SequenceEqual(y.Shape) &&
        x.Data.AsSpan().SequenceEqual(y.Data);

    internal static void Exercise(IRegionExecutor runtime, LibrarySchema schema)
    {
        var (program, input) = Case(schema);
        var binding = FxBinding.ForExecution(program, [input], 4096, false, default);
        if (binding.Program.Steps.Length != 2 || binding.Program.Steps[0].Contract?.Schema?.Overload != "out" ||
            binding.Program.Steps.Any(s => s.Contract?.Schema?.Name != "clone"))
            throw new InvalidDataException("A private allocation escaped its initializing write.");
        var actual = new FxRegionExecutor(runtime, default, 4096).Execute(program, [input], default).Single();
        if (!Equal(input, actual)) throw new InvalidDataException("A full copy changed a dense result.");
    }

    internal static void Run(string runtime, string model)
    {
        using var requests = Console.OpenStandardOutput();
        using var responses = Console.OpenStandardInput();
        var executor = new FxPipeExecutor(requests, responses);
        using var session = new PyTorchSession(runtime, model, Convert.FromHexString(Digest), executor, default);
        using var scope = new Frame();
        var torch = scope.Import("torch");
        var aten = scope.Attr(scope.Attr(torch, "ops"), "aten");
        var compiler = new FxCompiler(scope, torch);
        int calls = 0;
        foreach (var schema in AtenOperations.Signatures.Select(id => AtenOperations.Resolve(id.Name, id.Overload)!)
            .Where(AtenOperations.IsDenseAllocation).OrderBy(s => s.Signature, StringComparer.Ordinal))
        {
            using var f = new Frame();
            var codec = new Tensors(f, torch);
            var (program, input) = Case(schema);
            var (parsed, buffers) = AllocationReference.Evaluate(f, torch, aten, compiler, codec, program, [input], calls);
            if (parsed.Steps.Count != program.Steps.Count || parsed.Steps[^3].Call?.Name != schema.Name ||
                parsed.Steps[^3].Call?.Overload != schema.Overload)
                throw new InvalidDataException("The private allocation signature changed.");
            var result = executor.Execute(parsed, [input], default).Single();
            int budget = 4096;
            if (!Equal(input, result) || buffers.Any(t => !Equal(codec.Read(t, ref budget), result)) ||
                Frame.Int64(f.Invoke(buffers[^2], "is_set_to", buffers[^3])) != 1 ||
                Frame.Int64(f.Invoke(buffers[^1], "is_set_to", buffers[^3])) != 0 ||
                Frame.Int64(f.Invoke(buffers[0], "is_set_to", buffers[^3])) != 0 ||
                schema.WritesState && Frame.Int64(f.Invoke(buffers[^4], "is_set_to", buffers[^3])) != 1)
                throw new InvalidDataException("Storage, lifetime or payload mismatch for " + schema.Signature);
            ++calls;
        }
        if (calls != Count) throw new InvalidDataException("Missing private allocation.");
        Console.Error.WriteLine($"PASS {calls} dense temporary allocations fully initialized by clone.out vs PyTorch.");
    }
}
