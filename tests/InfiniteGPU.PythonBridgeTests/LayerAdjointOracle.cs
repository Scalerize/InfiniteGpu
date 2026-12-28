using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.PyTorch;
using static InfiniteGPU.TestHost.DelegationFixture;

namespace InfiniteGPU.PythonBridgeTests;

internal static class LayerAdjointOracle
{
    internal const int Outputs = 4;
    internal const int Calls = Outputs*2;
    private const int Budget = 1<<20;
    private const int Count = RecurrentAdjoint.Ports;
    private static LibrarySchema Forward(LibrarySchema schema) =>
        AtenOperations.Resolve(AtenOperations.ForwardLayer(schema.Name)!,"")!;

    private static FxRegion Direct(LibrarySchema schema,bool forged = false)
    {
        var forward = Forward(schema);
        var settings = LayerWrapperOracle.Options(forward);
        bool apple = forward.Name == "_lstm_mps", oneDnn = forward.Name == "mkldnn_rnn_layer";
        int[] source = apple ? [0,1,2,3,4,5,6] : [0,3,4,5,6,1,2];
        var steps = new List<FxStep>();
        int Copy(int x)
        {
            steps.Add(new(FxOp.Aten,x,Call:new("clone","",[x],new())));
            return 10+steps.Count-1;
        }
        for (int p = 0; p < forward.Outputs.Length; ++p)
            steps.Add(new(FxOp.Aten,0,Call:new(forward.Name,"",source,settings){Output=p}));
        int[] args = apple ? [7,8,9,13,14,0,15,1,2,3,4,5,6] : oneDnn ?
            [0,3,4,5,6,1,2,10,11,12,7,8,9,13] : [0,3,4,5,6,14,1,2,10,7,8,9,13];
        if (forged) args[apple ? 4 : args.Length-1] = 8;
        if (!apple && !oneDnn) settings = new([..settings.Values,new AtenIntegers("output_mask",[1,1,1,1])]);
        if (schema.WritesState)
        {
            int[] targets = oneDnn ? [0,3,4,5,6,1,2] : [0,1,2,3,4,5,6];
            args = [..args,..targets.Select(Copy)];
        }
        var call = new FxAtenCall(schema.Name,schema.Overload,args,settings);
        int start = 10+steps.Count;
        for (int p = 0; p < Count; ++p) steps.Add(new(FxOp.Aten,args[0],Call:call with { Output=p }));
        return new(0,10,steps,[..Enumerable.Range(start,Count).Select(Copy)]);
    }

    internal static void Exercise(IRegionExecutor runtime,LibrarySchema schema)
    {
        var graph = Direct(schema);
        FxTensor[] input = [..LayerWrapperOracle.Inputs(true),..LayerWrapperOracle.Inputs(true)[..3]];
        MemoryMarshal.Cast<byte,float>(input[7].Data).Fill(1f);
        var expected = LayerWrapperOracle.Inputs(true);
        MemoryMarshal.Cast<byte,float>(expected[2].Data).Fill(.4375f);
        for (int p = 5; p < 7; ++p)
            MemoryMarshal.Cast<byte,float>(expected[p].Data).Slice(4,2).Fill(2.125f);
        var actual = new FxRegionExecutor(runtime,default,Budget).Execute(graph,input,default);
        LayerWrapperOracle.Compare(expected,actual);
        foreach (var invalid in new[]{ Direct(schema,true),graph with { Outputs=[..graph.Outputs,13] } })
        {
            try { _ = FxBinding.ForExecution(invalid,input,Budget,false,default); }
            catch (Exception ex) when (ex is NotSupportedException or InvalidDataException) { continue; }
            throw new InvalidDataException("A forged or exposed reserve was accepted.");
        }
    }

    private static FxTensor[] Gradients(Frame f,nint torch,nint aten,Tensors codec,FxTensor[] input)
    {
        int previous = Api.PyObject_IsTrue(f.Invoke(torch,"is_grad_enabled"));
        if (previous < 0) throw Frame.Failed();
        try
        {
            f.Invoke(torch,"set_grad_enabled",f.Boolean(true));
            nint[] tensors = [..input.Select(codec.Write)];
            foreach (var t in tensors[..Count]) f.Invoke(t,"requires_grad_",f.Boolean(true));
            var result = LayerWrapperOracle.CpuLayer(f,aten,tensors);
            var grads = f.Invoke(f.Attr(torch,"autograd"),"grad",result,f.Tuple(tensors[..7]),f.Tuple(tensors[7..]));
            int budget = Budget;
            return [..Enumerable.Range(0,Count).Select(i =>
                codec.Read(f.Invoke(f.Item(grads,i),"contiguous"),ref budget))];
        }
        finally { f.Invoke(torch,"set_grad_enabled",f.Boolean(previous != 0)); }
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
        nint get = scope.Attr(scope.Import("operator"),"getitem");
        nint none = scope.Attr(scope.Import("builtins"),"None");
        var compiler = new FxCompiler(scope,torch);
        FxTensor[] input = [..LayerWrapperOracle.Inputs(false),..LayerWrapperOracle.Inputs(false)[..3]];
        var expected = Gradients(scope,torch,aten,new Tensors(scope,torch),input);
        int calls = 0;
        foreach (var id in AtenOperations.Signatures.Where(id => AtenOperations.ForwardLayer(id.Name) != null))
        {
            var schema = AtenOperations.Resolve(id.Name,id.Overload)!;
            var forward = Forward(schema);
            bool apple = forward.Name == "_lstm_mps", oneDnn = forward.Name == "mkldnn_rnn_layer";
            using var f = new Frame();
            var graph = f.Invoke(f.Attr(torch,"fx"),"Graph");
            var module = f.Invoke(f.Import("types"),"SimpleNamespace");
            Frame.Set(module,"graph",graph);
            nint[] x = [..input.Select((_,j) => f.Invoke(graph,"placeholder",f.String($"arg{j}")))];
            nint Node(nint fn,params nint[] args) => f.Invoke(graph,"call_function",fn,f.Tuple(args));
            nint At(nint target,int p) => Node(get,target,f.Integer(p));
            var first = f.Attr(f.Attr(aten,forward.Name),"default");
            var y = f.Invoke(graph,"call_function",first,f.Tuple([]),LayerWrapperOracle.Arguments(f,torch,forward,x));
            var dest = schema.WritesState ? x[..7].Select(v => Node(clone,v)).ToArray() : [];
            var kw = f.Own(Api.PyDict_New());
            void Set(string name,nint value)
            {
                if (Api.PyDict_SetItemString(kw,name,value) != 0) throw Frame.Failed();
            }
            ArithmeticOracle.SetKeywords(f,torch,kw,new(id.Name,id.Overload,[],LayerWrapperOracle.Options(forward)));
            if (!apple && !oneDnn) Set("output_mask",f.Tuple([..Enumerable.Repeat(f.Boolean(true),4)]));
            int[] order = [0,3,4,5,6,1,2];
            foreach (var port in schema.Inputs)
            {
                Set(port.Name,port.Name switch
                {
                    "input" => x[0], "hx" when port.List => f.Tuple(x[1..3]),
                    "hx" or "hx_" => x[1], "cx" or "cx_tmp" => x[2],
                    "weight" or "params" => f.Tuple(x[3..7]),
                    "weight1" or "weight2" or "weight3" or "weight4" => x[2+port.Name[^1]-'0'],
                    "grad_y" or "grad_output" => x[7], "grad_hy" => x[8], "grad_cy" => x[9],
                    "output" => At(y,0), "hy_" => At(y,1), "cy_" => At(y,2),
                    "workspace" or "reserve" or "z_state" => At(y,3),
                    "weight_buf" or "cell_state_fwd" => At(y,4),
                    "layersOutputs" => At(y,5), "dropout_state" => none,
                    "out1" when apple => f.Tuple(dest[1..3]),
                    "out2" or "out3" when port.List => f.Tuple(dest[3..7]),
                    _ when port.Out => dest[oneDnn ? order[port.Name[^1]-'0'] : port.Name[^1]-'0'],
                    _ => throw new InvalidDataException($"Unsupported adjoint argument {port.Name}.")
                });
            }
            var fn = f.Attr(f.Attr(aten,id.Name),id.Overload.Length == 0 ? "default" : id.Overload);
            var results = f.Invoke(graph,"call_function",fn,f.Tuple([]),kw);
            nint[] outputs;
            if (schema.WritesState) outputs = dest;
            else if (oneDnn) outputs = [.. new[]{0,5,6,1,2,3,4}.Select(i => At(results,i))];
            else
            {
                var state = apple ? At(results,1) : results;
                var weights = At(results,apple ? 2 : 3);
                outputs = [At(results,0),At(state,apple ? 0 : 1),At(state,apple ? 1 : 2),
                    ..Enumerable.Range(0,4).Select(i => At(weights,i))];
            }
            f.Invoke(graph,"output",f.Tuple([..outputs.Select(v => Node(clone,v))]));
            var compiled = compiler.Read(f,calls,module);
            if (compiled.Region.Steps.Count(s => s.Call?.Name == id.Name && s.Call.Overload == id.Overload) != Count)
                throw new InvalidDataException("An adjoint overload was lost.");
            LayerWrapperOracle.Compare(expected,executor.Execute(compiled.Region,input,default));
            ++calls;
        }
        if (calls != Calls) throw new InvalidDataException("Incomplete recurrent adjoint coverage.");
        Console.Error.WriteLine($"PASS {calls} FX LSTM adjoints via CPU aten.lstm.input and autograd.grad, private reserves.");
    }
}
