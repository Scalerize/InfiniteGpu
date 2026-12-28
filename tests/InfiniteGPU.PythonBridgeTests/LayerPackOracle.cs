using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.PyTorch;
using static InfiniteGPU.TestHost.DelegationFixture;

namespace InfiniteGPU.PythonBridgeTests;

internal static class LayerPackOracle
{
    internal const int Outputs = 2;
    internal const int Calls = Outputs*2;
    private const int Budget = 1<<20;
    private static LibrarySchema Layer => AtenOperations.Resolve("_cudnn_rnn","")!;
    private static AtenArguments Configuration(int width = 2) => new(
        new AtenInteger("weight_stride0",4),new AtenInteger("input_size",width),
        new AtenInteger("mode",2),new AtenInteger("hidden_size",2),new AtenInteger("proj_size",0),
        new AtenInteger("num_layers",1),new AtenFlag("batch_first",false),new AtenFlag("bidirectional",false));

    private static AtenArguments Seed(bool write,double rate = .25)
    {
        AtenArgument[] args = [new AtenNumber("dropout",rate),new AtenFlag("train",true),new AtenInteger("dropout_seed",73)];
        return write ? new(args) : new([..args,new AtenType("dtype",ScalarType.UInt8),new AtenText("device","cuda")]);
    }

    private static FxRegion Direct(LibrarySchema schema,out int opaque,int width=2,bool borrowed=false,double rate=.25)
    {
        bool state = schema.Name == AtenOperations.LayerState;
        bool packOut = schema.WritesState && !state;
        var steps = new List<FxStep>();
        int Add(FxAtenCall call)
        {
            steps.Add(new(FxOp.Aten,call.Slots.Length == 0 ? -1 : call.Slots[0],Call:call));
            return 7+steps.Count-1;
        }
        int Copy(int x) => Add(new("clone","",[x],new()));
        int Empty(bool bytes) => Add(new("new_zeros","",[0],bytes
            ? new(new AtenIntegers("size",[0]),new AtenType("dtype",ScalarType.UInt8))
            : new(new AtenIntegers("size",[0]))));
        int[] weights = [Copy(3),Copy(4),Copy(5),Copy(6)];
        int[] args = packOut ? [..weights,Empty(false)] : [..weights];
        if (borrowed) args[0] = 3;
        int buffer = Add(new(AtenOperations.LayerPack,packOut ? "out" : "",args,Configuration(width)));
        opaque = buffer;
        List<int> inputs = [0,..weights,buffer,1,2];
        if (state)
        {
            opaque = Add(new(AtenOperations.LayerState,schema.Overload,
                schema.WritesState ? [Empty(true)] : [],Seed(schema.WritesState,rate)));
            inputs.Add(opaque);
        }
        var layer = new FxAtenCall(Layer.Name,"",[..inputs],LayerWrapperOracle.Options(Layer));
        int first = Add(layer);
        for (int p = 1; p < 5; ++p) Add(layer with { Output=p });
        return new(0,7,steps,[Copy(first),Copy(first+1),Copy(first+2)]);
    }

    internal static void Exercise(IRegionExecutor runtime,LibrarySchema schema)
    {
        var graph = Direct(schema,out int hidden);
        var input = LayerWrapperOracle.Inputs(true);
        MemoryMarshal.Cast<byte,float>(input[2].Data).Fill(1f);
        var expected = LayerWrapperOracle.Inputs(true)[..3];
        // Zero gates halve c at every time step. The output gate is 1/2.
        float c = 1;
        var sequence = MemoryMarshal.Cast<byte,float>(expected[0].Data);
        for (int t = 0; t < 3; ++t)
        {
            c *= .5f;
            sequence.Slice(t*4,4).Fill(.5f*MathF.Tanh(c));
        }
        sequence[^4..].CopyTo(MemoryMarshal.Cast<byte,float>(expected[1].Data));
        MemoryMarshal.Cast<byte,float>(expected[2].Data).Fill(c);
        var original = input.Select(x => x.Data.ToArray()).ToArray();
        var actual = new FxRegionExecutor(runtime,default,Budget).Execute(graph,input,default);
        LayerWrapperOracle.Compare(expected,actual);
        if (input.Where((x,i) => !x.Data.AsSpan().SequenceEqual(original[i])).Any())
            throw new InvalidDataException("A caller parameter was repacked.");
        void Reject(FxRegion bad)
        {
            try { _ = FxBinding.ForExecution(bad,input,Budget,false,default); }
            catch (Exception ex) when (ex is NotSupportedException or InvalidDataException) { return; }
            throw new InvalidDataException("An external buffer reached a private layer.");
        }
        Reject(graph with { Outputs=[..graph.Outputs,hidden] });
        Reject(graph with { Outputs=[..graph.Outputs,7] });
        Reject(Direct(schema,out _,width:3));
        Reject(Direct(schema,out _,borrowed:true));
        if (schema.Name == AtenOperations.LayerState)
        {
            Reject(Direct(schema,out _,rate:0));
            Reject(Direct(schema,out _,rate:1));
        }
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
        nint layer = scope.Attr(scope.Attr(aten,Layer.Name),"default");
        var compiler = new FxCompiler(scope,torch);
        int calls = 0;
        foreach (var id in AtenOperations.Signatures.Where(id => id.Name is AtenOperations.LayerPack or AtenOperations.LayerState))
        {
            var schema = AtenOperations.Resolve(id.Name,id.Overload)!;
            bool seed = id.Name == AtenOperations.LayerState;
            bool packOut = schema.WritesState && !seed;
            using var f = new Frame();
            var codec = new Tensors(f,torch);
            var graph = f.Invoke(f.Attr(torch,"fx"),"Graph");
            var module = f.Invoke(f.Import("types"),"SimpleNamespace");
            Frame.Set(module,"graph",graph);
            var input = LayerWrapperOracle.Inputs(false);
            nint[] symbols = [..input.Select((_,j) => f.Invoke(graph,"placeholder",f.String($"arg{j}")))];
            nint Node(nint fn,params nint[] operands) => f.Invoke(graph,"call_function",fn,f.Tuple(operands));
            void Set(nint dict,string name,nint value)
            {
                if (Api.PyDict_SetItemString(dict,name,value) != 0) throw Frame.Failed();
            }
            nint Empty(bool bytes)
            {
                var kw = f.Own(Api.PyDict_New());
                if (bytes) Set(kw,"dtype",f.Attr(torch,"uint8"));
                return f.Invoke(graph,"call_function",zeros,f.Tuple([symbols[0],f.Tuple([f.Integer(0)])]),kw);
            }
            for (int i = 3; i < 7; ++i) symbols[i] = Node(clone,symbols[i]);
            var args = f.Own(Api.PyDict_New());
            Set(args,"weight_arr",f.Tuple(symbols[3..]));
            ArithmeticOracle.SetKeywords(f,torch,args,new(AtenOperations.LayerPack,"",[],Configuration()));
            if (packOut) Set(args,"out",Empty(false));
            var flatten = f.Attr(f.Attr(aten,AtenOperations.LayerPack),packOut ? "out" : "default");
            var buffer = f.Invoke(graph,"call_function",flatten,f.Tuple([]),args);
            var options = LayerWrapperOracle.Arguments(f,torch,Layer,symbols,weightBuffer:buffer);
            if (seed)
            {
                var init = f.Attr(f.Attr(aten,id.Name),schema.WritesState ? "out" : "default");
                var kw = f.Own(Api.PyDict_New());
                ArithmeticOracle.SetKeywords(f,torch,kw,new(id.Name,id.Overload,[],Seed(true)));
                if (schema.WritesState) Set(kw,"out",Empty(true));
                else
                {
                    Set(kw,"dtype",f.Attr(torch,"uint8"));
                    Set(kw,"device",f.String("cuda"));
                }
                Set(options,"dropout_state",f.Invoke(graph,"call_function",init,f.Tuple([]),kw));
            }
            var result = f.Invoke(graph,"call_function",layer,f.Tuple([]),options);
            f.Invoke(graph,"output",f.Tuple([..Enumerable.Range(0,3).Select(i => Node(clone,Node(get,result,f.Integer(i))))]));
            var compiled = compiler.Read(f,calls,module);
            if (compiled.Region.Steps.Count(s => s.Call?.Name == id.Name && s.Call.Overload == id.Overload) != 1)
                throw new InvalidDataException("Private layer helper was lost.");
            var reference = LayerWrapperOracle.CpuLayer(f,aten,[..input.Select(codec.Write)]);
            int budget = Budget;
            var expected = Enumerable.Range(0,3).Select(i =>
                codec.Read(f.Invoke(f.Item(reference,i),"contiguous"),ref budget)).ToArray();
            LayerWrapperOracle.Compare(expected,executor.Execute(compiled.Region,input,default));
            ++calls;
        }
        if (calls != Calls) throw new InvalidDataException("Incomplete layer helper coverage.");
        Console.Error.WriteLine($"PASS {calls} FX closed CUDA helper patterns vs CPU aten.lstm.input, no buffer or RNG ABI exposed.");
    }
}
