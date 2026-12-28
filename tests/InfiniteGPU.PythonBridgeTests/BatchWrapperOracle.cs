using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.PyTorch;
using static InfiniteGPU.TestHost.DelegationFixture;

namespace InfiniteGPU.PythonBridgeTests;

internal static class BatchWrapperOracle
{
    internal const int Calls = 20, Mutations = 2, Destinations = 8;
    private static FxTensor Vector(int[] shape, params float[] values) =>
        new(FxElementType.Float32, shape, MemoryMarshal.AsBytes(values.AsSpan()).ToArray());
    private sealed record Scenario(FxTensor[] Input, FxTensor[] Expected, AtenArguments Args, int[] Selected);

    private static Scenario Case(LibrarySchema schema)
    {
        int[] shape = [2,2,1,1];
        var x = Vector(shape,1,3,3,-1);
        var w = Vector([2],2,-1);
        var bias = Vector([2],.5f,-1);
        var mean = Vector([2],2,1);
        var running = Vector([2],0,3);
        var variance = Vector([2],2,5);
        float a = 1 / MathF.Sqrt(1.25f), b = 1 / MathF.Sqrt(4.25f);
        var inv = Vector([2],a,b);
        var name = schema.Name;
        bool vendor = Vendor(schema), reverse = name.EndsWith("_backward",StringComparison.Ordinal);
        int[] selected = [.. Enumerable.Range(0,schema.Outputs.Length).Where(p => !AtenOperations.HiddenBatchPort(name,p))];
        var options = new List<AtenArgument> { new AtenNumber(vendor ? "epsilon" : "eps",.25) };
        if (reverse)
        {
            var dy = Vector(shape,1,2,-1,3);
            List<FxTensor> inputs = name == "batch_norm_backward" ? [dy,x,w,mean,inv] : [x,dy,w,mean,inv];
            if (name != "miopen_batch_norm_backward") inputs.Add(new(FxElementType.UInt8,[1],[0]));
            if (!vendor)
            {
                if (name == "_batch_norm_impl_index_backward") options.Add(new AtenInteger("impl_index",0));
                options.Add(new AtenIntegers("output_mask",[1,1,1]));
                options.Add(new AtenFlag(name == "batch_norm_backward" ? "update" : "train",true));
            }
            float i = 2*a*(1-a*a), j = b*(.5f-2*b*b);
            return new([.. inputs],[Vector(shape,i,j,-i,-j),Vector([2],-2*a,-2*b),Vector([2],0,5)],
                new([.. options]),selected);
        }
        options.Add(new AtenNumber(vendor ? "exponential_average_factor" : "momentum", .25));
        if (name == "_batch_norm_impl_index") options.Add(new AtenFlag("cudnn_enabled",false));
        if (vendor || name is "_batch_norm_impl_index" or "_native_batch_norm_legit")
            options.Add(new AtenFlag("training",true));
        FxTensor[] operands = AtenOperations.BatchUsesRunningBuffers(name) ? [x,w,bias,running,variance] : [x,w,bias];
        if (name is "_native_batch_norm_legit_no_training" or "_batch_norm_no_update")
            return new(operands, [Vector(shape,.5f+2/1.5f,-1,.5f+6/1.5f,-1+4/MathF.Sqrt(5.25f))],
                new([.. options]), selected);
        List<FxTensor> values = [Vector(shape,.5f-2*a,-1-2*b,.5f+2*a,-1+2*b),mean,inv];
        if (name == "_batch_norm_with_update_functional")
            values.AddRange([Vector([2],.5f,2.5f),Vector([2],2,5.75f)]);
        return new(operands,[.. values],new([.. options]),selected);
    }

    private static bool Vendor(LibrarySchema schema) => schema.Name.StartsWith("cudnn_",StringComparison.Ordinal) ||
        schema.Name.StartsWith("miopen_",StringComparison.Ordinal);

    private static T[] Prepare<T>(LibrarySchema schema, T[] input, Func<T,T> clone, Func<bool,T> workspace)
    {
        var items = input.ToList();
        if (schema.Name is "_native_batch_norm_legit" or "_batch_norm_with_update")
        {
            items[3] = clone(input[3]);
            items[4] = clone(input[4]);
        }
        if (schema.Overload == "out")
            for (int p = 0; p < schema.Outputs.Length; ++p)
                items.Add(AtenOperations.HiddenBatchPort(schema.Name,p) ? workspace(p == 3) :
                    clone(input[p == 0 ? 0 : schema.Name.Contains("backward",StringComparison.Ordinal) ? 2 : 1]));
        return [.. items];
    }

    private static void Verify(LibrarySchema schema, FxTensor[] expected, IReadOnlyList<FxTensor> actual)
    {
        if (actual.Count != expected.Length) throw new InvalidDataException("A batch result was dropped.");
        for (int i = 0; i < expected.Length; ++i)
        {
            var a = expected[i];
            var b = actual[i];
            if (a.Type != b.Type || !a.Shape.SequenceEqual(b.Shape) || a.Data.Length != b.Data.Length)
                throw new InvalidDataException($"Batch type or shape differs for {schema.Signature}.");
            for (int j = 0; j < a.Data.Length; j += 4)
                if (!(MathF.Abs(BitConverter.ToSingle(a.Data,j) - BitConverter.ToSingle(b.Data,j)) <= 2e-6f))
                    throw new InvalidDataException($"Batch mismatch at {i}/{j / 4} in {schema.Signature}.");
        }
    }

    internal static void Exercise(IRegionExecutor runtime, LibrarySchema schema)
    {
        var sample = Case(schema);
        int n = sample.Input.Length;
        var steps = new List<FxStep>();
        int Clone(int src)
        {
            steps.Add(new(FxOp.Aten,src,Call:new("clone","",[src],new())));
            return n + steps.Count - 1;
        }
        int Workspace(bool bytes)
        {
            var args = new AtenArguments(new AtenIntegers("size",[1]),
                new AtenType("dtype",bytes ? ScalarType.UInt8 : ScalarType.Float32));
            steps.Add(new(FxOp.Aten,0,Call:new("new_zeros","",[0],args)));
            return n + steps.Count - 1;
        }
        int[] inputs = Prepare(schema,Enumerable.Range(0,n).ToArray(),Clone,Workspace);
        var call = new FxAtenCall(schema.Name,schema.Overload,inputs,sample.Args);
        int first = n + steps.Count;
        for (int p = 0; p < schema.Outputs.Length; ++p)
            steps.Add(new(FxOp.Aten,0,Call:call with { Output = p }));
        int[] outputs = [.. sample.Selected.Select(p => Clone(first+p))];
        var graph = new FxRegion(0,n,steps,outputs);
        Verify(schema,sample.Expected,new FxRegionExecutor(runtime,default,1<<20).Execute(graph,sample.Input,default));
        for (int p = 0; p < schema.Outputs.Length; ++p)
            if (AtenOperations.HiddenBatchPort(schema.Name,p)) Reject(first+p);
        if (schema.Name is "_native_batch_norm_legit" or "_batch_norm_with_update") Reject(inputs[3]);
        if (schema.Overload == "out") Reject(inputs[^1]);

        void Reject(int slot)
        {
            try { _ = FxBinding.ForExecution(graph with { Outputs = [.. outputs,slot] },sample.Input,1<<20,false,default); }
            catch (Exception ex) when (ex is NotSupportedException or InvalidDataException) { return; }
            throw new InvalidDataException("A workspace or mutation escaped.");
        }
    }
    internal static void Run(string runtime, string model)
    {
        using var requests = Console.OpenStandardOutput();
        using var responses = Console.OpenStandardInput();
        var executor = new FxPipeExecutor(requests, responses);
        using var session = new PyTorchSession(runtime, model, Convert.FromHexString(Digest), executor, default);
        using var scope = new Frame();
        nint torch = scope.Import("torch"), aten = scope.Attr(scope.Attr(torch, "ops"), "aten");
        nint builtins = scope.Import("builtins"), none = scope.Attr(builtins, "None");
        nint getItem = scope.Attr(scope.Import("operator"), "getitem");
        nint clone = scope.Attr(scope.Attr(aten, "clone"), "default");
        var compiler = new FxCompiler(scope, torch);
        int calls = 0, values = 0;
        foreach (var schema in AtenOperations.Signatures.Select(id => AtenOperations.Resolve(id.Name, id.Overload)!)
            .Where(AtenOperations.IsBatchWrapper).OrderBy(s => s.Signature, StringComparer.Ordinal))
        {
            var sample = Case(schema);
            int n = sample.Input.Length;
            var input = sample.Input;
            using var f = new Frame();
            var codec = new Tensors(f, torch);
            var graph = f.Invoke(f.Attr(torch, "fx"), "Graph");
            var module = f.Invoke(f.Import("types"), "SimpleNamespace");
            Frame.Set(module, "graph", graph);
            var op = f.Attr(f.Attr(aten, schema.Name), schema.Overload.Length == 0 ? "default" : schema.Overload);
            var symbols = input.Select((_, j) => f.Invoke(graph, "placeholder", f.String($"arg{j}"))).ToArray();
            var tensors = input.Select(codec.Write).ToArray();
            nint Call(nint fn, params nint[] args) => f.Invoke(graph, "call_function", fn, f.Tuple(args));
            nint[] Evaluate(bool native)
            {
                void Set(nint dict,string key,nint value)
                {
                    if (Api.PyDict_SetItemString(dict,key,value) != 0) throw Frame.Failed();
                }
                nint[] original = native ? tensors : symbols;
                nint Workspace(bool bytes)
                {
                    var opts = f.Own(Api.PyDict_New());
                    Set(opts,"dtype",f.Attr(torch,bytes ? "uint8" : "float32"));
                    var zeros = f.Attr(f.Attr(aten,"new_zeros"),"default");
                    var parameters = f.Tuple([original[0],f.Tuple([f.Integer(1)])]);
                    return native ? f.Own(Api.PyObject_Call(zeros,parameters,opts)) :
                        f.Invoke(graph,"call_function",zeros,parameters,opts);
                }
                nint Number(string text) => f.Invoke(builtins,"float",f.String(text));
                nint[] slots = Prepare(schema,original,s => native ? f.Call(clone,s) : Call(clone,s),Workspace);
                if (native && Vendor(schema))
                {
                    var quarter = Number("0.25");
                    var result = schema.Name.EndsWith("_backward",StringComparison.Ordinal)
                        ? f.Invoke(aten,"native_batch_norm_backward",slots[1],slots[0],slots[2],none,none,
                            slots[3],slots[4],f.Boolean(true),quarter,f.Tuple([f.Boolean(true),f.Boolean(true),f.Boolean(true)]))
                        : f.Invoke(aten,"native_batch_norm",slots[0],slots[1],slots[2],none,none,f.Boolean(true),quarter,quarter);
                    return [.. sample.Selected.Select(p => schema.Overload == "out"
                        ? f.Invoke(slots[n+p],"copy_",f.Item(result,p)) : f.Item(result,p))];
                }
                var kwargs = f.Own(Api.PyDict_New());
                int next = 0;
                foreach (var port in schema.Inputs)
                    Set(kwargs,port.Name,port.Name is "running_mean" or "running_var" &&
                        !AtenOperations.BatchUsesRunningBuffers(schema.Name) ? none : slots[next++]);
                foreach (var option in sample.Args.Values)
                    Set(kwargs, option.Name, option switch
                    {
                        AtenFlag flag => f.Boolean(flag.Value),
                        AtenInteger integer => f.Integer(checked((int)integer.Value)),
                        AtenNumber => Number("0.25"),
                        AtenIntegers => f.Tuple([f.Boolean(true),f.Boolean(true),f.Boolean(true)]),
                        _ => throw new InvalidDataException("Unknown normalization attribute.")
                    });
                nint ret = native ? f.Own(Api.PyObject_Call(op,f.Tuple([]),kwargs)) :
                    f.Invoke(graph,"call_function",op,f.Tuple([]),kwargs);
                return [.. sample.Selected.Select(p => native ? f.Item(ret,p) : Call(getItem,ret,f.Integer(p)))];
            }
            f.Invoke(graph,"output",f.Tuple([.. Evaluate(false).Select(s => Call(clone,s))]));
            var compiled = compiler.Read(f,calls,module);
            if (!compiled.TensorArguments.SequenceEqual(Enumerable.Range(0,input.Length)) ||
                compiled.Region.Steps.Count(s => s.Call?.Name == schema.Name && s.Call.Overload == schema.Overload) !=
                    schema.Outputs.Length) throw new InvalidDataException("Lost normalization or state projection.");
            int budget = 1 << 20;
            var expected = Evaluate(true).Select(t => codec.Read(f.Invoke(t,"contiguous"),ref budget)).ToArray();
            Verify(schema,sample.Expected,expected);
            Verify(schema,expected,executor.Execute(compiled.Region,input,default));
            values += expected.Sum(t => t.Data.Length / 4);
            ++calls;
        }
        if (calls != Calls) throw new InvalidDataException("Incomplete normalization coverage.");
        Console.Error.WriteLine($"PASS {calls} FX batch wrappers (12 direct CPU, 8 cuDNN/MIOpen via CPU PyTorch composition), {values} values.");
    }
}
