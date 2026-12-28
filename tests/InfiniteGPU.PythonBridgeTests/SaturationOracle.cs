using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.PyTorch;
using static InfiniteGPU.TestHost.DelegationFixture;

namespace InfiniteGPU.PythonBridgeTests;

internal static class SaturationOracle
{
    internal const string Name = "_saturate_weight_to_fp16";
    private static FxTensor Input => Tensor(-90001, -65504, -17.25f, -.03125f, 0, .1f, 65504, 100000);
    private static FxTensor Reference => Tensor(-65504, -65504, -17.25f, -.03125f, 0, .1f, 65504, 65504);

    private static FxTensor Tensor(params float[] values) =>
        new(FxElementType.Float32, [2, 4], MemoryMarshal.AsBytes(values.AsSpan()).ToArray());
    private static FxStep Step(string name, int slot) => new(FxOp.Aten, slot, Call: new(name, "", [slot], new()));

    internal static void Exercise(IRegionExecutor runtime, LibrarySchema schema)
    {
        var program = new FxRegion(0, 1, [Step("clone", 0), Step(Name, 1), Step("clone", 2)], [3]);
        var weights = Input;
        var binding = FxBinding.ForExecution(program, [weights], 1024, false, default);
        if (binding.Program.Steps.Length != 3 || !ReferenceEquals(binding.Program.Steps[1].Contract?.Schema, schema) ||
            binding.Program.Steps[1].Operation is not Clip)
            throw new InvalidDataException("A saturation call lost its bounded clip contract.");
        var actual = new FxRegionExecutor(runtime, default, 1024).Execute(program, [weights], default);
        Verify(actual.Single(), Reference);
        Verify(weights, Input);
        Reject(new(0, 1, [Step(Name, 0), Step("clone", 1)], [2]));
        Reject(program with { Outputs = [1, 3] });
        Reject(program with { Outputs = [2, 3] });
        Reject(new(0, 1, [Step("clone", 0), Step(Name, 1), Step("clone", 2), Step("clone", 1)], [3, 4]));

        static void Reject(FxRegion region)
        {
            try { _ = FxBinding.ForExecution(region, [Input], 1024, false, default); }
            catch (NotSupportedException) { return; }
            throw new InvalidDataException("A saturation write became observable.");
        }
    }

    internal static void Run(string runtime, string model)
    {
        using var requests = Console.OpenStandardOutput();
        using var responses = Console.OpenStandardInput();
        var executor = new FxPipeExecutor(requests, responses);
        using var session = new PyTorchSession(runtime, model, Convert.FromHexString(Digest), executor, default);
        using var f = new Frame();
        var torch = f.Import("torch");
        var aten = f.Attr(f.Attr(torch, "ops"), "aten");
        var codec = new Tensors(f, torch);
        var graph = f.Invoke(f.Attr(torch, "fx"), "Graph");
        var module = f.Invoke(f.Import("types"), "SimpleNamespace");
        Frame.Set(module, "graph", graph);
        var clone = f.Attr(f.Attr(aten, "clone"), "default");
        var saturation = f.Attr(f.Attr(aten, Name), "default");
        nint Call(nint fn, nint value) => f.Invoke(graph, "call_function", fn, f.Tuple([value]));
        var input = f.Invoke(graph, "placeholder", f.String("weight"));
        var result = Call(clone, Call(saturation, Call(clone, input)));
        f.Invoke(graph, "output", f.Tuple([result]));
        var parsed = new FxCompiler(f, torch).Read(f, 0, module);
        if (parsed.Region.Steps.Count != 3 || parsed.Region.Steps[1].Call?.Name != Name)
            throw new InvalidDataException("Missing exact saturation contract.");
        Verify(executor.Execute(parsed.Region, [Input], default).Single(), Reference);

        nint original = codec.Write(Input);
        nint hidden = f.Call(clone, original);
        nint actual = f.Call(clone, f.Call(saturation, hidden));
        int budget = 1024;
        Verify(codec.Read(original, ref budget), Input);
        Verify(codec.Read(hidden, ref budget), Reference);
        Verify(codec.Read(actual, ref budget), Reference);
        Console.Error.WriteLine("PASS saturation vs PyTorch CPU, private mutation and eight exact FP32 values.");
    }

    private static void Verify(FxTensor x, FxTensor expected)
    {
        if (x.Type != expected.Type || !x.Shape.SequenceEqual(expected.Shape) || !x.Data.SequenceEqual(expected.Data))
            throw new InvalidDataException("Incorrect saturated weight.");
    }
}
