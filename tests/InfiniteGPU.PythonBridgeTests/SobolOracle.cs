using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.PyTorch;
using static InfiniteGPU.TestHost.DelegationFixture;

namespace InfiniteGPU.PythonBridgeTests;

internal static class SobolOracle
{
    internal const int Writes = 3;
    internal const int Calls = Writes + 1;
    private sealed record Example(FxRegion Region, FxTensor[] Inputs, FxTensor[] Expected, AtenArguments Settings);

    private static Example Sample(LibrarySchema schema)
    {
        const int half = 1 << 29;
        static FxTensor Ints(int[] shape,params long[] values) =>
            new(FxElementType.Int64,shape,MemoryMarshal.AsBytes(values.AsSpan()).ToArray());
        long[] basis = new long[60];
        for (int j = 0; j < 30; ++j)
        {
            basis[j] = half >> j;
            // Each odd bit of j duplicates the corresponding block in the
            // Sierpinski/Pascal construction for dimension two.
            for (int k = 0; k <= j; ++k)
                if ((k & ~j) == 0) basis[30+j] |= (long)half >> k;
        }
        var directions = Ints([2,30],basis);
        var origin = Ints([2],0,0);
        var next = Ints([2],half/2,3*half/2);
        var settings = new List<AtenArgument> { new AtenInteger("dimension",2) };
        FxTensor[] inputs;
        FxTensor[] expected;
        if (schema.Name == "_sobol_engine_initialize_state_")
        {
            inputs = [Ints([2,30],new long[60])];
            expected = [directions];
        }
        else if (schema.Name == "_sobol_engine_scramble_")
        {
            long[] bits = new long[1800];
            bits[30] = 1;
            bits[900+2*30+1] = 1;
            inputs = [directions, Ints([2,30,30],bits)];
            basis[0] |= half/2;
            for (int j = 30; j < 60; ++j)
                if ((basis[j] & half/2) != 0) basis[j] ^= half/4;
            expected = [Ints([2,30],basis)];
        }
        else
        {
            inputs = [origin,directions];
            settings.Add(new AtenInteger("n",3));
            settings.Add(new AtenInteger("num_generated",0));
            float[] values = [.5f,.5f,.75f,.25f,.25f,.75f];
            expected = schema.WritesState ? [next] :
                [new(FxElementType.Float32,[3,2],MemoryMarshal.AsBytes(values.AsSpan()).ToArray()),next];
            if (!schema.WritesState) settings.Add(new AtenType("dtype",ScalarType.Float32));
        }
        var steps = new List<FxStep>();
        int[] slots = [.. Enumerable.Range(0,inputs.Length)];
        static FxStep Clone(int slot) => new(FxOp.Aten,slot,Call:new("clone","",[slot],new()));
        if (schema.WritesState)
        {
            steps.Add(Clone(0));
            slots[0] = inputs.Length;
        }
        var args = new AtenArguments([.. settings]);
        for (int port = 0; port < expected.Length; ++port)
            steps.Add(new(FxOp.Aten,slots[0],Call:new(schema.Name,"",slots,args) { Output = port }));
        if (schema.WritesState) steps.Add(Clone(inputs.Length+1));
        return new(new(0,inputs.Length,steps,[.. Enumerable.Range(inputs.Length+steps.Count-expected.Length,
            expected.Length)]),inputs,expected,args);
    }

    private static void Check(FxTensor expected, FxTensor received)
    {
        if (expected.Type != received.Type || !expected.Shape.SequenceEqual(received.Shape) ||
            !expected.Data.AsSpan().SequenceEqual(received.Data))
            throw new InvalidDataException("A point or direction differed from the Sobol reference.");
    }

    internal static void Exercise(IRegionExecutor runtime, LibrarySchema schema)
    {
        var sample = Sample(schema);
        var actual = new FxRegionExecutor(runtime,default,1<<20).Execute(sample.Region,sample.Inputs,default);
        if (actual.Count != sample.Expected.Length) throw new InvalidDataException();
        for (int i = 0; i < actual.Count; ++i) Check(sample.Expected[i],actual[i]);
    }

    internal static void Run(string runtime,string model)
    {
        using var requests = Console.OpenStandardOutput();
        using var responses = Console.OpenStandardInput();
        var executor = new FxPipeExecutor(requests,responses);
        using var session = new PyTorchSession(runtime,model,Convert.FromHexString(Digest),executor,default);
        using var lifetime = new Frame();
        var torch = lifetime.Import("torch");
        var aten = lifetime.Attr(lifetime.Attr(torch,"ops"),"aten");
        var compiler = new FxCompiler(lifetime,torch);
        int calls = 0;
        foreach (var id in AtenOperations.Signatures.Where(id => id.Name.StartsWith("_sobol_engine_",StringComparison.Ordinal)))
        {
            var schema = AtenOperations.Resolve(id.Name,id.Overload)!;
            var sample = Sample(schema);
            using var f = new Frame();
            var codec = new Tensors(f,torch);
            var graph = f.Invoke(f.Attr(torch,"fx"),"Graph");
            var module = f.Invoke(f.Import("types"),"SimpleNamespace");
            Frame.Set(module,"graph",graph);
            nint op = f.Attr(f.Attr(aten,id.Name),"default");
            nint clone = f.Attr(f.Attr(aten,"clone"),"default");
            var symbols = sample.Inputs.Select((_,i) => f.Invoke(graph,"placeholder",f.String($"arg{i}"))).ToArray();
            var originals = sample.Inputs.Select(codec.Write).ToArray();
            nint Invoke(nint[] args,bool symbolic)
            {
                if (schema.WritesState)
                    args[0] = symbolic ? f.Invoke(graph,"call_function",clone,f.Tuple([args[0]])) : f.Call(clone,args[0]);
                var kw = f.Own(Api.PyDict_New());
                ArithmeticOracle.SetKeywords(f,torch,kw,new(id.Name,"",[],sample.Settings));
                for (int k = 0; k < args.Length; ++k)
                    if (Api.PyDict_SetItemString(kw,schema.Inputs[k].Name,args[k]) != 0) throw Frame.Failed();
                var result = symbolic ? f.Invoke(graph,"call_function",op,f.Tuple([]),kw) :
                    f.Own(Api.PyObject_Call(op,f.Tuple([]),kw));
                if (!schema.WritesState) return result;
                return symbolic ? f.Invoke(graph,"call_function",clone,f.Tuple([result])) : f.Call(clone,result);
            }
            var output = Invoke(symbols,true);
            if (!schema.WritesState)
            {
                var get = f.Attr(f.Import("operator"),"getitem");
                output = f.Tuple([f.Invoke(graph,"call_function",get,f.Tuple([output,f.Integer(0)])),
                    f.Invoke(graph,"call_function",get,f.Tuple([output,f.Integer(1)]))]);
            }
            f.Invoke(graph,"output",output);
            var reference = Invoke(originals,false);
            var compiled = compiler.Read(f,calls,module);
            if (!compiled.Region.Steps.Any(s => s.Call?.Name == id.Name)) throw new InvalidDataException("Missing Sobol call.");
            var actual = executor.Execute(compiled.Region,sample.Inputs,default);
            if (actual.Count != sample.Expected.Length) throw new InvalidDataException("Missing Sobol output.");
            int budget = 8192;
            for (int j = 0; j < actual.Count; ++j)
                Check(codec.Read(schema.WritesState ? reference : f.Item(reference,j),ref budget),actual[j]);
            ++calls;
        }
        if (calls != Calls) throw new InvalidDataException();
        Console.Error.WriteLine($"PASS {calls} direct PyTorch CPU Sobol calls, including both state and point projections.");
    }
}
