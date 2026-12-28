using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.PyTorch;
using static InfiniteGPU.TestHost.DelegationFixture;

namespace InfiniteGPU.PythonBridgeTests;

internal static partial class SampleOracle
{
    internal const int ActivationCalls = 8;
    private static readonly float[] ActivationInputs = [2,-0f,3,0,-1,.25f,-2,4,-.125f];
    private static readonly FxTensor[] ActivationVectors =
    [
        new(FxElementType.Float32,[9],MemoryMarshal.AsBytes(ActivationInputs.AsSpan()).ToArray()),
        new(FxElementType.Float32,[9],MemoryMarshal.AsBytes(new float[]{9,8,7,6,5,4,3,2,1}.AsSpan()).ToArray())
    ];

    private static T[] ActivationSlots<T>(LibrarySchema schema,T[] inputs,Func<T,T> clone) => schema.Name switch
    {
        "rrelu_with_noise_" => [clone(inputs[0]),clone(inputs[1])],
        "rrelu_with_noise" when schema.Overload == "out" => [inputs[0],clone(inputs[1]),clone(inputs[0])],
        "rrelu_with_noise" => [inputs[0],clone(inputs[1])],
        _ => inputs
    };

    internal static void ExerciseActivation(IRegionExecutor runtime, LibrarySchema schema)
    {
        var steps = new List<FxStep>();
        int Clone(int src)
        {
            steps.Add(new(FxOp.Aten,src,Call:new("clone","",[src],new())));
            return 1 + steps.Count;
        }
        int[] slots = ActivationSlots(schema,new[] {0,1},Clone);
        int start = 2 + steps.Count;
        var args = new AtenArguments(new AtenNumber("upper",.5),new AtenFlag("training",true));
        for (int i = 0; i < schema.Outputs.Length; ++i)
            steps.Add(new(FxOp.Aten,slots[0],Call:new(schema.Name,schema.Overload,slots,args){Output=i}));
        var outputs = Enumerable.Range(start,schema.Outputs.Length).Select(Clone).ToArray();
        var graph = new FxRegion(0,2,steps,outputs);
        var request = FxSampling.Reserve(graph,ActivationVectors,default);
        if (request.Inputs.Length != 3 || request.Inputs[2].Type != FxElementType.Int64 ||
            request.Inputs[2].Data.Length != ActivationInputs.Length * 8)
            throw new InvalidDataException("A slope group must have a single replay input.");
        var actual = new FxRegionExecutor(runtime,default,1<<20).Execute(request.Region,request.Inputs,default);
        for (int i = 0; i < ActivationInputs.Length; ++i)
        {
            float x = ActivationInputs[i], slope = x <= 0 ? .125f : 1f;
            if (BitConverter.ToInt32(actual[0].Data,4*i) != BitConverter.SingleToInt32Bits(x*slope) ||
                actual.Count > 1 && BitConverter.ToSingle(actual[1].Data,4*i) != slope)
                throw new InvalidDataException("Incorrect slope sequence or sign.");
        }
        if (!schema.WritesState) return;
        var alias = request.Region with { Outputs = [.. request.Region.Outputs,slots[1]+1] };
        try { _ = FxBinding.ForExecution(alias,request.Inputs,1<<20,false,default); }
        catch (NotSupportedException) { return; }
        throw new InvalidDataException("The private slope buffer escaped.");
    }

    internal static void RunActivation(string runtime, string model)
    {
        using var requests = Console.OpenStandardOutput();
        using var responses = Console.OpenStandardInput();
        var executor = new FxPipeExecutor(requests, responses);
        using var session = new PyTorchSession(runtime, model, Convert.FromHexString(Digest), executor, default);
        using var scope = new Frame();
        nint torch = scope.Import("torch"), aten = scope.Attr(scope.Attr(torch,"ops"),"aten");
        var generator = scope.Attr(torch,"default_generator");
        var clone = scope.Attr(scope.Attr(aten,"clone"),"default");
        var getItem = scope.Attr(scope.Import("operator"),"getitem");
        var compiler = new FxCompiler(scope,torch);
        int calls = 0, values = 0;
        foreach (var id in AtenOperations.Signatures.Where(i => AtenOperations.IsRandomActivation(i.Name)))
        foreach (bool training in new[] {false,true})
        {
            var schema = AtenOperations.Resolve(id.Name,id.Overload)!;
            using var f = new Frame();
            var codec = new Tensors(f,torch);
            var graph = f.Invoke(f.Attr(torch,"fx"),"Graph");
            var module = f.Invoke(f.Import("types"),"SimpleNamespace");
            Frame.Set(module,"graph",graph);
            var op = f.Attr(f.Attr(aten,id.Name),id.Overload.Length == 0 ? "default" : id.Overload);
            var symbols = ActivationVectors.Select((_,j) => f.Invoke(graph,"placeholder",f.String($"arg{j}"))).ToArray();
            var tensors = ActivationVectors.Select(codec.Write).ToArray();
            nint Call(nint fn,params nint[] args) => f.Invoke(graph,"call_function",fn,f.Tuple(args));
            nint[] Evaluate(bool native)
            {
                var slots = ActivationSlots(schema,native ? tensors : symbols,s => native ? f.Call(clone,s) : Call(clone,s));
                nint kwargs = f.Own(Api.PyDict_New());
                if (slots.Length == 3 && Api.PyDict_SetItemString(kwargs,"out",slots[2]) != 0) throw Frame.Failed();
                var builtins = f.Import("builtins");
                var args = f.Tuple([slots[0],slots[1],f.Invoke(builtins,"float",f.String("0.125")),
                    f.Invoke(builtins,"float",f.String("0.5")),f.Boolean(training)]);
                nint result = native ? f.Own(Api.PyObject_Call(op,args,kwargs)) :
                    f.Invoke(graph,"call_function",op,args,kwargs);
                nint Get(int i) => native ? f.Item(result,i) : Call(getItem,result,f.Integer(i));
                return schema.Outputs.Length == 1 ? [result] : [Get(0),Get(1)];
            }
            f.Invoke(graph,"output",f.Tuple([.. Evaluate(false).Select(s => Call(clone,s))]));
            var compiled = compiler.Read(f,calls,module);
            if (!compiled.TensorArguments.SequenceEqual([0,1]) ||
                !compiled.Region.Steps.Any(s => s.Call?.Name == id.Name && s.Call.Overload == id.Overload))
                throw new InvalidDataException("Lost the selected randomized activation overload.");
            int budget = 8192;
            var before = f.Invoke(generator,"get_state");
            var expected = Evaluate(true).Select(t => codec.Read(f.Invoke(t,"contiguous"),ref budget)).ToArray();
            var after = f.Invoke(generator,"get_state");
            f.Invoke(generator,"set_state",before);
            var actual = training ? FxSampling.Execute(torch,compiled.Region,ActivationVectors,executor,default)
                : executor.Execute(compiled.Region,ActivationVectors,default);
            AssertState(f,torch,generator,after);
            if (expected.Length != actual.Count || !actual.Zip(expected).All(pair =>
                pair.First.Type == pair.Second.Type && pair.First.Shape.SequenceEqual(pair.Second.Shape) &&
                pair.First.Data.AsSpan().SequenceEqual(pair.Second.Data)))
                throw new InvalidDataException($"RReLU mismatch for {schema.Signature}, training={training}.");
            values += actual.Count * ActivationInputs.Length;
            ++calls;
        }
        if (calls != ActivationCalls) throw new InvalidDataException("Incomplete activation coverage.");
        Console.Error.WriteLine($"PASS {calls} direct RReLU CPU checks, {values} exact values and generator states.");
    }
}
