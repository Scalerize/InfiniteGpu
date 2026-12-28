using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.PyTorch;
using static InfiniteGPU.TestHost.DelegationFixture;

namespace InfiniteGPU.PythonBridgeTests;

internal static class LayerWrapperOracle
{
    internal const int Outputs = 4;
    internal const int Calls = Outputs*2;
    private const int Budget = 1<<20;

    // Canonical inputs are X, h, c, Wi, Wh, bi, bh. Choose I = H so
    // output destinations can be private clones, and B != T to detect transposition.
    internal static FxTensor[] Inputs(bool zeros)
    {
        int position = 1;
        FxTensor Tensor(params int[] dims)
        {
            var numbers = new float[dims.Aggregate(1,(a,b) => a*b)];
            if (!zeros)
                for (int i = 0; i < numbers.Length; ++i)
                    numbers[i] = ((position++ * 7) % 29 - 14) / 32f;
            return new(FxElementType.Float32,dims,MemoryMarshal.AsBytes(numbers.AsSpan()).ToArray());
        }
        return [Tensor(3,2,2),Tensor(1,2,2),Tensor(1,2,2),Tensor(8,2),Tensor(8,2),Tensor(8),Tensor(8)];
    }

    internal static AtenArguments Options(LibrarySchema schema)
    {
        AtenArgument Value(SchemaAttribute attr) => attr.Name switch
        {
            "mode" or "hidden_size" => new AtenInteger(attr.Name,2),
            "weight_stride0" => new AtenInteger(attr.Name,4),
            "num_layers" => new AtenInteger(attr.Name,1),
            "proj_size" => new AtenInteger(attr.Name,0),
            "dropout" => new AtenNumber(attr.Name,0),
            "has_biases" or "train" => new AtenFlag(attr.Name,true),
            "bidirectional" or "batch_first" or "reverse" => new AtenFlag(attr.Name,false),
            "batch_sizes" => new AtenIntegers(attr.Name,[]),
            _ => throw new InvalidDataException("A vendor layer added an attribute.")
        };
        return new([.. schema.Attributes.Select(Value)]);
    }

    private static FxRegion Direct(LibrarySchema schema, out int first)
    {
        List<int> args = schema.Name == "_lstm_mps" ? [0,1,2,3,4,5,6] : [0,3,4,5,6,1,2];
        var steps = new List<FxStep>();
        int Copy(int x)
        {
            steps.Add(new(FxOp.Aten,x,Call:new("clone","",[x],new())));
            return 7+steps.Count-1;
        }
        if (schema.WritesState)
        {
            for (int p = 0; p < 3; ++p) args.Add(Copy(p));
            for (int p = 3; p < schema.Outputs.Length; ++p)
            {
                args.Add(7+steps.Count);
                steps.Add(new(FxOp.Aten,0,Call:new("new_zeros","",[0],new(new AtenIntegers("size",[1]),
                    new AtenType("dtype",AtenOperations.ReserveType(schema.Name,p))))));
            }
        }
        first = 7+steps.Count;
        var call = new FxAtenCall(schema.Name,schema.Overload,[..args],Options(schema));
        for (int p = 0; p < schema.Outputs.Length; ++p) steps.Add(new(FxOp.Aten,0,Call:call with { Output=p }));
        return new(0,7,steps,[Copy(first),Copy(first+1),Copy(first+2)]);
    }

    internal static void Exercise(IRegionExecutor runtime,LibrarySchema schema)
    {
        var graph = Direct(schema,out int first);
        var input = Inputs(true);
        var actual = new FxRegionExecutor(runtime,default,Budget).Execute(graph,input,default);
        Compare(input[..3],actual);
        for (int p = 3; p < schema.Outputs.Length; ++p)
        {
            try { _ = FxBinding.ForExecution(graph with { Outputs = [..graph.Outputs,first+p] }, input,Budget,false,default); }
            catch (Exception ex) when (ex is NotSupportedException or InvalidDataException) { continue; }
            throw new InvalidDataException("An opaque backend reserve escaped.");
        }
    }

    internal static void Compare(FxTensor[] expected,IReadOnlyList<FxTensor> actual)
    {
        if (expected.Length != actual.Count) throw new InvalidDataException("Missing LSTM result.");
        for (int i = 0; i < actual.Count; ++i)
        {
            if (actual[i].Type != FxElementType.Float32 || !actual[i].Shape.SequenceEqual(expected[i].Shape))
                throw new InvalidDataException("Changed LSTM layout.");
            var left = MemoryMarshal.Cast<byte,float>(expected[i].Data);
            var right = MemoryMarshal.Cast<byte,float>(actual[i].Data);
            for (int j = 0; j < left.Length; ++j)
                if (!(MathF.Abs(left[j]-right[j]) <= 2e-6f + 1e-5f*MathF.Abs(left[j])))
                    throw new InvalidDataException($"LSTM mismatch at port {i}, element {j}.");
        }
    }

    internal static nint Arguments(Frame f,nint torch,LibrarySchema schema,nint[] values,
        Func<int,nint>? allocate = null,nint weightBuffer = 0)
    {
        var attributes = f.Own(Api.PyDict_New());
        var states = f.Tuple(values[1..3]);
        var weights = f.Tuple(values[3..7]);
        var none = f.Attr(f.Import("builtins"),"None");
        ArithmeticOracle.SetKeywords(f,torch,attributes,new(schema.Name,schema.Overload,[],Options(schema)));
        foreach (var port in schema.Inputs)
        {
            nint value = port.Out ? (allocate ?? throw new InvalidDataException())(port.Name[^1]-'0') : port.Name switch
            {
                "input" => values[0],
                "hx" when port.List => states,
                "weight" or "params" => weights,
                "hx" or "hx_" => values[1],
                "cx" or "cx_" => values[2],
                "weight_buf" when weightBuffer != 0 => weightBuffer,
                "weight_buf" or "dropout_state" => none,
                "weight0" or "weight1" or "weight2" or "weight3" => values[3+port.Name[^1]-'0'],
                _ => throw new InvalidDataException("Unknown LSTM argument.")
            };
            if (Api.PyDict_SetItemString(attributes,port.Name,value) != 0) throw Frame.Failed();
        }
        return attributes;
    }

    internal static nint CpuLayer(Frame f,nint aten,nint[] values)
    {
        var lstm = f.Attr(f.Attr(aten,"lstm"),"input");
        var parameters = f.Tuple([values[0],f.Tuple(values[1..3]),f.Tuple(values[3..7]),f.Boolean(true),
            f.Integer(1),f.Integer(0),f.Boolean(true),f.Boolean(false),f.Boolean(false)]);
        return f.Own(Api.PyObject_Call(lstm,parameters,0));
    }

    internal static void Run(string runtime,string model)
    {
        using var requests = Console.OpenStandardOutput();
        using var responses = Console.OpenStandardInput();
        var executor = new FxPipeExecutor(requests,responses);
        using var session = new PyTorchSession(runtime,model,Convert.FromHexString(Digest),executor,default);
        using var scope = new Frame();
        nint torch = scope.Import("torch"), aten = scope.Attr(scope.Attr(torch,"ops"),"aten");
        nint clone = scope.Attr(scope.Attr(aten,"clone"),"default");
        nint zeros = scope.Attr(scope.Attr(aten,"new_zeros"),"default");
        nint get = scope.Attr(scope.Import("operator"),"getitem");
        var compiler = new FxCompiler(scope,torch);
        int calls = 0, direct = 0;
        foreach (var id in AtenOperations.Signatures.Where(id => AtenOperations.IsLayerWrapper(id.Name)))
        {
            var schema = AtenOperations.Resolve(id.Name,id.Overload)!;
            var input = Inputs(false);
            using var f = new Frame();
            var codec = new Tensors(f,torch);
            var graph = f.Invoke(f.Attr(torch,"fx"),"Graph");
            var module = f.Invoke(f.Import("types"),"SimpleNamespace");
            Frame.Set(module,"graph",graph);
            var symbols = input.Select((_,j) => f.Invoke(graph,"placeholder",f.String($"arg{j}"))).ToArray();
            var tensors = input.Select(codec.Write).ToArray();
            nint op = f.Attr(f.Attr(aten,id.Name),id.Overload.Length == 0 ? "default" : id.Overload);
            nint Node(nint fn,params nint[] args) => f.Invoke(graph,"call_function",fn,f.Tuple(args));
            void Set(nint dict,string name,nint value)
            {
                if (Api.PyDict_SetItemString(dict,name,value) != 0) throw Frame.Failed();
            }
            nint[] Evaluate(bool symbolic)
            {
                var values = symbolic ? symbols : tensors;
                // MPS, cuDNN and MIOpen are checked against the public CPU
                // tensor semantics, never against a made-up vendor reserve.
                if (!symbolic && id.Name != "mkldnn_rnn_layer")
                {
                    var result = CpuLayer(f,aten,values);
                    return [.. Enumerable.Range(0,3).Select(p => schema.WritesState ?
                        f.Invoke(f.Call(clone,values[p]),"copy_",f.Item(result,p)) : f.Item(result,p))];
                }

                nint Native(nint method,nint kwargs)
                {
                    var result = Api.PyObject_Call(method,f.Tuple([]),kwargs);
                    if (result != 0) return f.Own(result);
                    var error = f.Own(Api.PyErr_GetRaisedException());
                    var message = Frame.Text(f.Call(f.Attr(f.Import("builtins"),"str"),error),1024);
                    throw new InvalidDataException($"oneDNN recurrent reference failed for {id.Overload}: {message}");
                }

                nint Allocate(int p)
                {
                    if (p < 3) return symbolic ? Node(clone,values[p]) : f.Call(clone,values[p]);
                    if (!symbolic)
                    {
                        // Keep the reserve private and use the exact native layout.
                        var pure = AtenOperations.Resolve(id.Name,"")!;
                        var reference = Native(f.Attr(f.Attr(aten,id.Name),"default"),Arguments(f,torch,pure,values));
                        var reserve = f.Item(reference,p);
                        if (reserve == f.Attr(f.Import("builtins"),"None"))
                            throw new InvalidDataException("oneDNN training returned an undefined LSTM reserve.");
                        return f.Invoke(torch,"empty_like",reserve);
                    }
                    var dtype = AtenOperations.ReserveType(id.Name,p);
                    var opts = f.Own(Api.PyDict_New());
                    Set(opts,"dtype",f.Attr(torch,dtype == ScalarType.UInt8 ? "uint8" : "float32"));
                    var args = f.Tuple([values[0],f.Tuple([f.Integer(1)])]);
                    return f.Invoke(graph,"call_function",zeros,args,opts);
                }
                nint tuple;
                if (symbolic)
                    tuple = f.Invoke(graph,"call_function",op,f.Tuple([]),Arguments(f,torch,schema,values,Allocate));
                else
                {
                    // PyTorchSession disables grad mode. oneDNN needs it as well as train=true
                    // to materialize the workspace for both the layout probe and the out call.
                    // Keep the inputs detached, as required by the native out overload.
                    var previous = f.Invoke(torch,"is_grad_enabled");
                    try
                    {
                        f.Invoke(torch,"set_grad_enabled",f.Boolean(true));
                        tuple = Native(op,Arguments(f,torch,schema,values,Allocate));
                    }
                    finally { f.Invoke(torch,"set_grad_enabled",previous); }
                }
                return [.. Enumerable.Range(0,3).Select(p => symbolic ? Node(get,tuple,f.Integer(p)) : f.Item(tuple,p))];
            }
            f.Invoke(graph,"output",f.Tuple([.. Evaluate(true).Select(s => Node(clone,s))]));
            var compiled = compiler.Read(f,calls,module);
            if (compiled.Region.Steps.Count(s => s.Call?.Name == id.Name && s.Call.Overload == id.Overload) !=
                schema.Outputs.Length) throw new InvalidDataException("A vendor layer overload was lost.");
            int budget = Budget;
            var reference = Evaluate(false).Select(t => codec.Read(f.Invoke(t,"contiguous"),ref budget)).ToArray();
            Compare(reference,executor.Execute(compiled.Region,input,default));
            ++calls;
            if (id.Name == "mkldnn_rnn_layer") ++direct;
        }
        if (calls != Calls || direct != 2) throw new InvalidDataException("Incomplete recurrent layer coverage.");
        Console.Error.WriteLine($"PASS {calls} FX LSTM wrappers, {direct} oneDNN and {calls-direct} via CPU aten.lstm.input.");
    }
}
