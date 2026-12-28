using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.PyTorch;
using static InfiniteGPU.TestHost.DelegationFixture;

namespace InfiniteGPU.PythonBridgeTests;

/// <summary>Import the PyTorch 1.9 Tensor[] graph. The native 2.10 overloads
/// must still reject it. A dense PyTorch reference checks all time steps.</summary>
internal static class ImportedLayerOracle
{
    internal const int Calls = 4;
    private const int Budget = 1 << 20;
    private const string Pack = "fbgemm_pack_quantized_matrix";

    private sealed class Example
    {
        internal readonly bool Lstm, Packed;
        internal readonly int State, FirstWeight, Batch, Width, Hidden;
        internal readonly FxTensor[] Cell, Inputs;
        internal readonly FxRegion Program;
        internal readonly LibrarySchema Schema;

        internal Example(LibrarySchema schema,int frames)
        {
            Schema = schema;
            Lstm = schema.Name == "quantized_lstm";
            Packed = schema.Overload == "data_legacy";
            var sample = QuantizedCellOracle.Example(schema.Name + "_cell");
            Cell = sample.Inputs;
            Batch = Cell[0].Shape[0];
            Width = Cell[0].Shape[1];
            Hidden = Cell[1].Shape[1];
            State = Packed ? 2 : 1;
            FirstWeight = State + (Lstm ? 2 : 1);
            var original = MemoryMarshal.Cast<byte,float>(Cell[0].Data);
            var x = new float[frames * original.Length];
            for (int i = 0; i < frames; ++i)
                for (int j = 0; j < original.Length; ++j)
                    x[i*original.Length+j] = original[(j+i)%original.Length] / (i+1);
            List<FxTensor> values = [new(FxElementType.Float32,
                Packed ? [frames*Batch,Width] : [frames,Batch,Width],MemoryMarshal.AsBytes(x.AsSpan()).ToArray())];
            if (Packed) values.Add(new(FxElementType.Int64,[frames],
                MemoryMarshal.AsBytes(Enumerable.Repeat((long)Batch,frames).ToArray().AsSpan()).ToArray()));
            for (int i = 1; i <= (Lstm ? 2 : 1); ++i)
                values.Add(new(FxElementType.Float32,[1,Batch,Hidden],Cell[i].Data));
            values.AddRange(Cell.AsSpan(Lstm ? 3 : 2));
            var attributes = sample.Program.Steps[2].Call!.Arguments.Values;
            foreach (var scale in attributes.OfType<AtenNumber>())
                values.Add(new(FxElementType.Float32,[],BitConverter.GetBytes((float)scale.Value)));
            foreach (var zero in attributes.OfType<AtenInteger>())
                values.Add(new(FxElementType.Int64,[],BitConverter.GetBytes(zero.Value)));
            Inputs = [..values];
            int n = Inputs.Length;
            List<AtenArgument> args = [new AtenFlag("has_biases",true),new AtenInteger("num_layers",1),
                new AtenNumber("dropout",0),new AtenFlag("train",false),new AtenFlag("bidirectional",false)];
            if (!Packed) args.Add(new AtenFlag("batch_first",false));
            int[] slots = [..Enumerable.Range(0,FirstWeight+4),n,n+1,..Enumerable.Range(FirstWeight+4,6)];
            var layer = new FxAtenCall(schema.Name,schema.Overload,slots,new([..args]));
            var steps = new List<FxStep>();
            foreach (int matrix in new[] { FirstWeight, FirstWeight+1 })
                steps.Add(new(FxOp.Aten,matrix,Call:new(Pack,"",[matrix],new())));
            for (int i = 0; i < schema.Outputs.Length; ++i)
                steps.Add(new(FxOp.Aten,0,Call:layer with { Output = i }));
            Program = new(0,n,steps,[..Enumerable.Range(n+2,schema.Outputs.Length)]);
        }
    }

    internal static void Exercise(IRegionExecutor runtime,LibrarySchema schema)
    {
        var test = new Example(schema,1);
        var original = test.Program;
        var inputs = test.Inputs;
        var outputs = new FxRegionExecutor(runtime,default,Budget).Execute(original,inputs,default);
        if (!outputs[0].Data.AsSpan().SequenceEqual(outputs[1].Data) ||
            !outputs[0].Shape.SequenceEqual(test.Packed ? [test.Batch,test.Hidden] : new[]{1,test.Batch,test.Hidden}) ||
            outputs.Skip(1).Any(t => !t.Shape.SequenceEqual([1,test.Batch,test.Hidden])))
            throw new InvalidDataException("A single frame did not return its final state.");
        QuantizedCellOracle.CheckProjection(schema.Name+"_cell",test.Cell,
            [..outputs.Skip(1).Select(t => new FxTensor(t.Type,[test.Batch,test.Hidden],t.Data))]);

        void Reject(FxRegion program,bool training = false)
        {
            try { FxBinding.ForExecution(program,inputs,Budget,training,default); }
            catch (Exception e) when (e is NotSupportedException or InvalidDataException) { return; }
            throw new InvalidDataException("An unproven archived layer was accepted.");
        }
        Reject(original,true);
        Reject(original with { Outputs = [inputs.Length,..original.Outputs.Skip(1)] });
        var swapped = original.Steps.ToArray();
        (swapped[0],swapped[1]) = (swapped[1],swapped[0]);
        Reject(original with { Steps = swapped });
        foreach (int field in new[]{4,5,6,7,8,9})
        {
            var bytes = inputs[test.FirstWeight+field].Data;
            byte[] copy = [..bytes];
            if (field <= 5) bytes[0] ^= 1;
            else Array.Fill(bytes,(byte)0x7f);
            Reject(original);
            copy.CopyTo(bytes,0);
        }
        if (test.Packed)
        {
            inputs[1].Data[0]--;
            Reject(original);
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
        var compiler = new FxCompiler(scope,torch);
        nint get = scope.Attr(scope.Import("operator"),"getitem");
        nint pack = scope.Attr(scope.Attr(aten,Pack),"default");
        const int frames = 3;
        int calls = 0;
        foreach (string name in new[]{"quantized_gru","quantized_lstm"})
        foreach (string mode in new[]{"data_legacy","input_legacy"})
        {
            var sample = new Example(AtenOperations.Resolve(name,mode)!,frames);
            using var f = new Frame();
            var codec = new Tensors(f,torch);
            var graph = f.Invoke(f.Attr(torch,"fx"),"Graph");
            var module = f.Invoke(f.Import("types"),"SimpleNamespace");
            Frame.Set(module,"graph",graph);
            nint op = f.Attr(f.Attr(aten,name),mode);
            nint[] symbols = [..sample.Inputs.Select((_,j) => f.Invoke(graph,"placeholder",f.String($"arg{j}")))];
            nint Node(nint target,params nint[] args) => f.Invoke(graph,"call_function",target,f.Tuple(args));
            int w = sample.FirstWeight, state = sample.State;
            nint[] Arguments(nint[] values,bool symbolic)
            {
                List<nint> args = [values[0]];
                if (sample.Packed) args.Add(values[1]);
                args.Add(sample.Lstm ? f.Tuple([values[state],values[state+1]]) : values[state]);
                // A direct call must reject before attempting to interpret the
                // two legacy handles. The FX graph itself must prove both packs.
                nint Packed(int slot) => symbolic ? Node(pack,values[slot]) : values[slot];
                args.Add(f.Tuple([..values[w..(w+4)],Packed(w),Packed(w+1),..values[(w+4)..]]));
                args.AddRange([f.Boolean(true),f.Integer(1),f.Own(Api.PyFloat_FromDouble(0)),
                    f.Boolean(false),f.Boolean(false)]);
                if (!sample.Packed) args.Add(f.Boolean(false));
                return [..args];
            }
            nint output = Node(op,Arguments(symbols,true));
            f.Invoke(graph,"output",f.Tuple([..Enumerable.Range(0,sample.Schema.Outputs.Length)
                .Select(p => Node(get,output,f.Integer(p)))]));
            var program = compiler.Read(f,calls,module).Region;
            if (program.Steps.Count != sample.Program.Steps.Count ||
                !program.Outputs.SequenceEqual(sample.Program.Outputs)) throw new InvalidDataException("Lost archived ports.");
            nint[] tensors = [..sample.Inputs.Select(codec.Write)];
            nint result = Api.PyObject_Call(op,f.Tuple(Arguments(tensors,false)),0);
            if (result != 0)
            {
                f.Own(result);
                throw new InvalidDataException("The legacy overload unexpectedly ran in PyTorch 2.10.");
            }
            var error = f.Own(Api.PyErr_GetRaisedException());
            string message = Frame.Text(f.Call(f.Attr(f.Import("builtins"),"str"),error),1024);
            if (!message.Contains("with List[Tensor] for parameters is no longer supported",StringComparison.Ordinal))
                throw new InvalidDataException("Unexpected legacy rejection: "+message);
            var expected = Reference(f,torch,aten,codec,tensors,sample,frames);
            LayerWrapperOracle.Compare(expected,executor.Execute(program,sample.Inputs,default));
            ++calls;
        }
        if (calls != Calls) throw new InvalidDataException("Missing imported layer.");
        Console.Error.WriteLine($"PASS {calls} PyTorch 1.9 INT8 graph conversions, {frames} frames each, " +
            "dense CPU references and verified PyTorch 2.10 legacy rejections.");
    }

    private static FxTensor[] Reference(Frame f,nint torch,nint aten,Tensors codec,nint[] inputs,
        Example sample,int frames)
    {
        int w = sample.FirstWeight;
        nint Quantized(nint x)
        {
            nint codes = f.Invoke(aten,"quantize_per_tensor_dynamic",x,f.Attr(torch,"quint8"),f.Boolean(false));
            return f.Invoke(codes,"dequantize");
        }
        nint Weight(int side)
        {
            nint raw = f.Invoke(inputs[w+side],"float");
            return f.Invoke(f.Invoke(raw,"sub",inputs[w+8+side]),"mul",inputs[w+6+side]);
        }
        nint Add(nint x,nint y) => f.Invoke(x,"add",y);
        nint Mul(nint x,nint y) => f.Invoke(x,"mul",y);
        nint Sigmoid(nint x) => f.Invoke(x,"sigmoid");
        nint Tanh(nint x) => f.Invoke(x,"tanh");
        nint zero = f.Integer(0), one = f.Integer(1), groups = f.Integer(sample.Lstm ? 4 : 3);
        nint hidden = f.Invoke(inputs[sample.State],"squeeze",zero);
        nint cell = sample.Lstm ? f.Invoke(inputs[sample.State+1],"squeeze",zero) : 0;
        var stream = f.Invoke(aten,"linear",Quantized(inputs[0]),Weight(0),inputs[w+2]);
        var rows = f.Invoke(stream,"reshape",f.Tuple([f.Integer(frames),f.Integer(sample.Batch),f.Integer(-1)]));
        var recurrent = Weight(1);
        var sequence = new nint[frames];
        for (int i = 0; i < frames; ++i)
        {
            var a = f.Invoke(f.Invoke(rows,"select",zero,f.Integer(i)),"chunk",groups,one);
            var b = f.Invoke(f.Invoke(aten,"linear",Quantized(hidden),recurrent,inputs[w+3]),"chunk",groups,one);
            nint Gate(int j) => Sigmoid(Add(f.Item(a,j),f.Item(b,j)));
            if (sample.Lstm)
            {
                cell = Add(Mul(Gate(1),cell),Mul(Gate(0),Tanh(Add(f.Item(a,2),f.Item(b,2)))));
                hidden = Mul(Gate(3),Tanh(cell));
            }
            else
            {
                var candidate = Tanh(Add(f.Item(a,2),Mul(Gate(0),f.Item(b,2))));
                hidden = Add(candidate,Mul(Gate(1),f.Invoke(hidden,"sub",candidate)));
            }
            sequence[i] = hidden;
        }
        int remaining = Budget;
        var y = codec.Read(f.Invoke(torch,sample.Packed ? "cat" : "stack",f.Tuple(sequence)),ref remaining);
        var h = codec.Read(f.Invoke(hidden,"unsqueeze",zero),ref remaining);
        return sample.Lstm ? [y,h,codec.Read(f.Invoke(cell,"unsqueeze",zero),ref remaining)] : [y,h];
    }
}
