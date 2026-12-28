using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.PyTorch;
using static InfiniteGPU.TestHost.DelegationFixture;

namespace InfiniteGPU.PythonBridgeTests;

internal static partial class MatrixOracle
{
    internal const int QuantizedAllocationOutputs = 3;

    private static LibrarySchema Schema(string name, string overload = "") =>
        AtenOperations.Resolve(name, overload) ?? throw new InvalidDataException("Missing quantizer signature.");

    private static (FxRegion Region, FxTensor[] Inputs, FxTensor Output) Allocation(string name, bool written)
    {
        bool channel = name == "_empty_per_channel_affine_quantized";
        bool template = name == "empty_quantized";
        string writer = channel ? "quantize_per_channel" : "quantize_per_tensor";
        var sample = Encoded(Schema(writer));
        FxTensor[] inputs = template ? sample.Results : sample.Inputs;
        int n = inputs.Length;
        var steps = new List<FxStep>();
        if (template) steps.Add(new(FxOp.Aten, 0, Call: new("dequantize", "self", [0], new())));
        var size = new AtenIntegers("size", [.. sample.Results[0].Shape.Select(x => (long)x)]);
        int[] sources = channel ? [1, 2] : template ? [0] : [];
        var settings = template ? new AtenArguments(size) : new AtenArguments([size, .. sample.Arguments.Values]);
        int[] sourceInputs = channel ? [0, 1, 2] : [template ? n : 0];
        if (written)
        {
            int previous = n + steps.Count;
            steps.Add(new(FxOp.Aten, sourceInputs[0], Call: new(writer, "", sourceInputs, sample.Arguments)));
            sources = [.. sources, previous];
            settings = new([.. settings.Values.Where(a => a.Name != "dtype")]);
        }
        var destination = new FxAtenCall(name, written ? "out" : "", sources, settings);
        int target = n + steps.Count;
        steps.Add(new(FxOp.Aten, sources.Length > 0 ? sources[0] : -1, Call: destination));
        int[] operands = [.. sourceInputs, target];
        steps.Add(new(FxOp.Aten, operands[0], Call: new(writer, "out", operands, sample.Arguments)));
        steps.Add(new(FxOp.Aten, target + 1, Call: new("clone", "", [target + 1], new())));
        return (new(0, n, steps, [target + 2]), inputs, sample.Results[0]);
    }

    internal static void ExerciseAllocation(IRegionExecutor runtime, LibrarySchema schema)
    {
        var (program, inputs, output) = Allocation(schema.Name, schema.WritesState);
        var binding = FxBinding.ForExecution(program, inputs, 4096, false, default);
        if (binding.Program.Steps.Length != program.Steps.Count - (schema.WritesState ? 2 : 1) ||
            binding.Program.Steps[^2].Operation is not QuantizedTensorOperation ||
            binding.Program.Steps.Any(s => s.Contract?.Schema == schema) ||
            !Equal(output, new FxRegionExecutor(runtime, default, 4096).Execute(program, inputs, default).Single()))
            throw new InvalidDataException("An allocation survived its sole overwrite.");
        int slot = program.InputCount + program.Steps.Count - 3;
        if (schema.WritesState)
        {
            Reject(program with { Outputs = [slot - 1, slot + 2] });
            var other = program.Steps.ToArray();
            var create = other[^4].Call!;
            var wrongType = create.Arguments.Values.Select(arg => arg is AtenType type
                ? (AtenArgument)new AtenType(type.Name, type.Value == ScalarType.Int8 ? ScalarType.UInt8 : ScalarType.Int8)
                : arg);
            other[^4] = other[^4] with { Call = create with { Arguments = new([.. wrongType]) } };
            Reject(program with { Steps = other });
            var allocate = other[^3].Call!;
            int[] external = [.. allocate.Slots.AsSpan()[..^1], 0];
            other = program.Steps.ToArray();
            other[^3] = other[^3] with { Call = allocate with { Slots = external } };
            Reject(program with { Steps = other });
        }
        Reject(program with { Outputs = [slot] });
        Reject(program with { Steps = program.Steps.SkipLast(2).ToArray(), Outputs = [slot] });
        var steps = program.Steps.ToArray();
        var allocation = steps[^3].Call!;
        var bad = allocation.Arguments.Values.Select(a => a.Name == "size"
            ? new AtenIntegers("size", [100, 200]) : a).ToArray();
        steps[^3] = steps[^3] with { Call = allocation with { Arguments = new(bad) } };
        Reject(program with { Steps = steps });
        steps = program.Steps.ToArray();
        var writer = steps[^2].Call!;
        var wrong = writer.Arguments.Values.Select(a => a.Name switch
        {
            "axis" => new AtenInteger("axis", 0), "scale" => new AtenNumber("scale", .25), _ => a
        }).ToArray();
        steps[^2] = steps[^2] with { Call = writer with { Arguments = new(wrong) } };
        Reject(program with { Steps = steps });
        var late = new FxStep(FxOp.Aten, slot, Call: new("int_repr", "", [slot], new()));
        Reject(program with { Steps = [.. program.Steps, late], Outputs = [slot + 2, slot + 3] });

        void Reject(FxRegion region)
        {
            try { _ = FxBinding.ForExecution(region, inputs, 4096, false, default); }
            catch (Exception e) when (e is NotSupportedException or InvalidDataException) { return; }
            throw new InvalidDataException("The graph exposed an uninitialized or incompatible quantized tensor.");
        }
    }

    internal static void Allocations(string runtime, string model, bool written = false)
    {
        using var requests = Console.OpenStandardOutput();
        using var responses = Console.OpenStandardInput();
        var executor = new FxPipeExecutor(requests, responses);
        using var session = new PyTorchSession(runtime, model, Convert.FromHexString(Digest), executor, default);
        using var f = new Frame();
        var torch = f.Import("torch");
        var aten = f.Attr(f.Attr(torch, "ops"), "aten");
        var compiler = new FxCompiler(f, torch);
        var codec = new Tensors(f, torch);
        int calls = 0;
        foreach (var name in new[] { "_empty_affine_quantized", "_empty_per_channel_affine_quantized", "empty_quantized" })
        {
            var (program, inputs, output) = Allocation(name, written);
            var (parsed, buffers) = AllocationReference.Evaluate(f, torch, aten, compiler, codec, program, inputs, calls);
            if (parsed.Steps.Count != program.Steps.Count || parsed.Steps[^3].Call?.Name != name ||
                parsed.Steps[^3].Call?.Overload != (written ? "out" : ""))
                throw new InvalidDataException("Allocation identity changed.");
            var result = executor.Execute(parsed, inputs, default).Single();
            int budget = 4096;
            // Do not touch the allocation until its writer has returned.
            if (!Equal(result, output) || !Equal(result, codec.Read(buffers[^1], ref budget)) ||
                !Equal(result, codec.Read(buffers[^3], ref budget)) ||
                written && !Equal(result, codec.Read(buffers[^4], ref budget)))
                throw new InvalidDataException("Incorrect quantized destination.");
            for (int i = 0; i < inputs.Length; ++i)
                if (!Equal(inputs[i], codec.Read(buffers[i], ref budget)))
                    throw new InvalidDataException("A quantized scratch buffer changed its source.");
            calls++;
        }
        Console.Error.WriteLine($"PASS {calls} private quantized buffer{(written ? " out" : "")} contracts and complete overwrites vs native PyTorch.");
    }
}
