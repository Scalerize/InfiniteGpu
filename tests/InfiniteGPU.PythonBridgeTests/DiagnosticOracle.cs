using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.PyTorch;
using InfiniteGPU.TestHost;

namespace InfiniteGPU.PythonBridgeTests;

internal static class DiagnosticOracle
{
    internal const int Outputs = 8;

    private sealed record Sample(FxTensor[] Inputs, AtenArguments Options, FxTensor Expected);

    private static Sample Example(LibrarySchema schema)
    {
        static FxTensor Floats(params float[] values) =>
            new(FxElementType.Float32, [values.Length], MemoryMarshal.AsBytes(values.AsSpan()).ToArray());
        static FxTensor Integers(params int[] values) =>
            new(FxElementType.Int32, [values.Length], MemoryMarshal.AsBytes(values.AsSpan()).ToArray());
        var first = Floats(10, -4, 8);
        var second = Floats(3, -2, 9);
        switch (schema.Name)
        {
            case "_test_ambiguous_defaults":
                return new([first], new(), new(FxElementType.Int64, [],
                    BitConverter.GetBytes(schema.Overload == "a" ? 1L : 2L)));
            case "_test_autograd_multiple_dispatch" when schema.Overload == "ntonly":
                return new([first], new(new AtenFlag("b", true)), first);
            case "_test_autograd_multiple_dispatch_view" or "_test_autograd_multiple_dispatch_view_copy":
                if (schema.WritesState) return new([first], new(), first);
                return new([new(first.Type, [1, 3], first.Data)], new(), first);
            case "_test_check_tensor":
                var truth = new FxTensor(FxElementType.Bool, [3], [1, 1, 1]);
                return new([truth], new(), truth);
            case "_test_functorch_fallback":
                return new([first, second], new(), first);
            case "_test_optional_intlist" or "_test_optional_filled_intlist":
                return new([Integers(10, -4)], new(new AtenIntegers("addends", [3, 5])), Integers(13, 1));
            case "_test_optional_floatlist":
                return new([first], new(new AtenFloats("addends", [0.25f, 4, -7.5f])), Floats(10.25f, 0, 0.5f));
            case "_test_parallel_materialize":
                return new([first], new(new AtenInteger("num_parallel", 1)), first);
            case "_test_serialization_subcmul":
                return new([first, second], new(new AtenInteger("alpha", 2)), Floats(4, 0, -10));
            default:
                return new([first], new(), first);
        }
    }

    private static void Equal(FxTensor expected, FxTensor actual)
    {
        if (expected.Type != actual.Type || !expected.Shape.SequenceEqual(actual.Shape) ||
            !expected.Data.AsSpan().SequenceEqual(actual.Data))
            throw new InvalidDataException("A diagnostic result had the wrong type, shape or content.");
    }

    internal static void Exercise(IRegionExecutor runtime, LibrarySchema schema)
    {
        var sample = Example(schema);
        var region = new TensorCase(sample.Inputs, sample.Options, []).Region(schema);
        var binding = FxBinding.ForExecution(region, sample.Inputs, 4096, false, default);
        binding.Program.ValidateReachability();
        if (!binding.Program.Steps.Any(s => ReferenceEquals(s.Contract?.Schema, schema)))
            throw new InvalidDataException("A diagnostic call lost its exact source contract.");
        var executor = new FxRegionExecutor(runtime, default, 4096);
        Equal(sample.Expected, executor.Execute(region, sample.Inputs, default).Single());
        if (schema.Name != "_test_check_tensor") return;
        try
        {
            FxBinding.ForExecution(region, [new(FxElementType.Bool, [3], [1, 0, 1])], 4096, false, default);
            throw new InvalidOperationException("A failed predicate was accepted.");
        }
        catch (InvalidDataException) { }
    }

    internal static void Compare(nint torch, nint aten, List<string> failures)
    {
        int compared = 0;
        foreach (var (name, overload) in AtenOperations.Signatures)
        {
            var schema = AtenOperations.Resolve(name, overload)!;
            if (!AtenOperations.IsDiagnostic(schema)) continue;
            try
            {
                Compare(torch, aten, schema, Example(schema));
                compared++;
            }
            catch (Exception error) when (SignatureEvidence.MayContinue(error))
            {
                failures.Add($"{name}.{overload} reference ({error.GetType().Name})");
            }
        }
        Console.Error.WriteLine($"Compared {compared} diagnostic signatures against the ATen dispatcher.");
    }

    private static void Compare(nint torch, nint aten, LibrarySchema schema, Sample sample)
    {
        using var f = new Frame();
        var codec = new Tensors(f, torch);
        var function = f.Attr(f.Attr(aten, schema.Name), schema.Overload.Length == 0 ? "default" : schema.Overload);
        var values = sample.Inputs.Select(t => codec.Write(t)).ToList();
        foreach (var option in sample.Options.Values)
        {
            values.Add(option switch
            {
                AtenInteger item => f.Integer(checked((int)item.Value)),
                AtenFlag flag => f.Boolean(flag.Value),
                AtenIntegers list => f.Tuple(list.Values.Select(v => f.Integer(checked((int)v))).ToArray()),
                AtenFloats list => f.Tuple(list.Values.Select(v => f.Own(Api.PyFloat_FromDouble(v))).ToArray()),
                _ => throw new InvalidDataException()
            });
        }
        var arguments = f.Own(Api.PyDict_New());
        if (schema.WritesState &&
            Api.PyDict_SetItemString(arguments, "out", f.Invoke(torch, "empty_like", values[0])) != 0)
            throw Frame.Failed();
        var result = f.Own(Api.PyObject_Call(function, f.Tuple([.. values]), arguments));
        int remaining = 4096;
        Equal(sample.Expected, codec.Read(f.Invoke(result, "contiguous"), ref remaining));
    }
}
