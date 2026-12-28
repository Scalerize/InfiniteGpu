using System.Runtime.InteropServices;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime.PyTorch;
using static InfiniteGPU.TestHost.DelegationFixture;

namespace InfiniteGPU.PythonBridgeTests;

internal static class QuantizedLayerOracle
{
    internal const int Calls = 8;
    private const int Budget = 1<<20;

    // FBGEMM and X86 provide this packer. Other CPU builds can declare
    // the schema but explicitly reject the operation for their engine.
    private static nint Pack(Frame f,nint producer,nint matrix,nint bias)
    {
        nint result = Api.PyObject_Call(producer,f.Tuple([matrix,bias]),0);
        if (result != 0) return f.Own(result);
        var error = f.Own(Api.PyErr_GetRaisedException());
        var builtins = f.Import("builtins");
        if (Frame.Int64(f.Call(f.Attr(builtins,"isinstance"),error,f.Attr(builtins,"RuntimeError"))) != 1)
            throw new InvalidDataException("A native FP16 recurrent packer failed.");
        string message = Frame.Text(f.Call(f.Attr(builtins,"str"),error),1024);
        if (message is not ("This PyTorch installation was not built with FBGEMM operators" or
            "quantized::linear_prepack_fp16 is currently not supported by QNNPACK" or
            "quantized::linear_prepack_fp16 is currently not supported by ONEDNN") &&
            !message.StartsWith("Didn't find engine for operation quantized::linear_prepack_fp16 ",StringComparison.Ordinal))
            throw new InvalidDataException("Unexpected recurrent packing failure: "+message);
        return 0;
    }

    internal static void Run(string runtime,string model)
    {
        using var requests = Console.OpenStandardOutput();
        using var responses = Console.OpenStandardInput();
        var executor = new FxPipeExecutor(requests,responses);
        using var session = new PyTorchSession(runtime,model,Convert.FromHexString(Digest),executor,default);
        using var scope = new Frame();
        nint torch = scope.Import("torch"), ops = scope.Attr(torch,"ops");
        nint aten = scope.Attr(ops,"aten"), quantized = scope.Attr(ops,"quantized");
        nint linear = scope.Attr(scope.Attr(quantized,AtenOperations.LayerPackFormat),"default");
        nint pair = scope.Attr(scope.Attr(quantized,"make_quantized_cell_params_fp16"),"default");
        nint half = scope.Attr(torch,"float16");
        nint get = scope.Attr(scope.Import("operator"),"getitem");
        var compiler = new FxCompiler(scope,torch);
        int calls = 0, direct = 0;
        foreach (var id in AtenOperations.Signatures.Where(id => AtenOperations.IsQuantizedLayer(id.Name) &&
            id.Overload is "input" or "data"))
        foreach (bool both in new[]{ false,true })
        {
            var schema = AtenOperations.Resolve(id.Name,id.Overload)!;
            int layers = both ? 2 : 1;
            var test = new RecurrentOracle.Fixture(schema,true,layers,both,both && id.Overload == "input");
            bool lstm = id.Name == "quantized_lstm";
            using var f = new Frame();
            var codec = new Tensors(f,torch);
            var target = f.Attr(f.Attr(aten,id.Name),id.Overload);
            var graph = f.Invoke(f.Attr(torch,"fx"),"Graph");
            var module = f.Invoke(f.Import("types"),"SimpleNamespace");
            Frame.Set(module,"graph",graph);
            nint[] symbols = [..test.Inputs.Select((_,j) => f.Invoke(graph,"placeholder",f.String($"arg{j}")))];
            int packs = layers*(both ? 2 : 1);
            int start = symbols.Length - 4*packs;
            // Deliberately off the binary16 lattice. Rounding either bias or
            // leaving either weight at full precision is detectable.
            for (int i = start; i < test.Inputs.Count; ++i)
            {
                var values = MemoryMarshal.Cast<byte,float>(test.Inputs[i].Data);
                for (int j = 0; j < values.Length; ++j) values[j] += (i % 3 + j % 4 + 1)/37001f;
            }
            nint Node(nint fn,params nint[] args) => f.Invoke(graph,"call_function",fn,f.Tuple(args));
            nint[]? Params(nint[] tensors,bool symbolic)
            {
                var groups = new nint[packs];
                for (int i = 0; i < packs; ++i)
                {
                    int w = start+4*i;
                    nint Weight(int k) => symbolic ? Node(linear,tensors[k],tensors[k+2]) :
                        Pack(f,linear,tensors[k],tensors[k+2]);
                    nint wi = Weight(w);
                    if (wi == 0) return null;
                    nint wh = Weight(w+1);
                    if (wh == 0) throw new InvalidDataException("Inconsistent CPU packer support.");
                    groups[i] = symbolic ? Node(pair,wi,wh) : f.Call(pair,wi,wh);
                }
                return groups;
            }

            var kw = f.Own(Api.PyDict_New());
            if (lstm && Api.PyDict_SetItemString(kw,"dtype",half) != 0) throw Frame.Failed();
            var output = f.Invoke(graph,"call_function",target,test.Arguments(f,symbols,Params(symbols,true)!),kw);
            f.Invoke(graph,"output",f.Tuple([..Enumerable.Range(0,schema.Outputs.Length)
                .Select(p => Node(get,output,f.Integer(p)))]));
            var compiled = compiler.Read(f,calls,module);
            if (compiled.Region.Steps.Count != schema.Outputs.Length ||
                compiled.Region.Steps.Any(s => s.Call?.Name != id.Name || s.Call.Overload != id.Overload))
                throw new InvalidDataException("A packed recurrent layer overload was lost.");

            nint[] tensors = [..test.Inputs.Select(codec.Write)];
            nint reference;
            if (Params(tensors,false) is { } parameters)
            {
                reference = f.Own(Api.PyObject_Call(target,test.Arguments(f,tensors,parameters),kw));
                ++direct;
            }
            else
            {
                var dense = f.Attr(f.Attr(aten,lstm ? "lstm" : "gru"),id.Overload);
                for (int i = start; i < tensors.Length; ++i)
                    if ((i-start)%4 < 2) tensors[i] = f.Invoke(f.Invoke(tensors[i],"half"),"float");
                reference = f.Own(Api.PyObject_Call(dense,test.Arguments(f,tensors),0));
            }
            int budget = Budget;
            var expected = Enumerable.Range(0,schema.Outputs.Length).Select(i =>
                codec.Read(f.Invoke(f.Item(reference,i),"contiguous"),ref budget)).ToArray();
            LayerWrapperOracle.Compare(expected,executor.Execute(compiled.Region,test.Inputs,default));
            ++calls;
        }
        if (calls != Calls) throw new InvalidDataException("Incomplete recurrent FP16 coverage.");
        Console.Error.WriteLine($"PASS {calls} FX quantized recurrent layers, direct {direct}, explicit CPU half/float + GRU/LSTM {calls-direct}.");
    }
}
