using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge.CPython;
using static InfiniteGPU.PythonBridge.CPython.Api;

namespace InfiniteGPU.PythonBridge;

/// <summary>The only readable inputs are the current invocation's dense values, by ordinal
/// (input0.bin, input1.bin, ...). Save creates a private checkpoint in this same scope.</summary>
internal sealed class SessionFiles
{
    private readonly Dictionary<nint, LibrarySchema> _bindings = [];
    private readonly nint _torch, _none, _integer, _boolean, _string, _device;
    private Lease? _active;

    internal SessionFiles(Frame f, nint torch, nint aten, nint builtins)
    {
        _torch = torch;
        _none = f.Attr(builtins, "None");
        _integer = f.Attr(builtins, "int");
        _boolean = f.Attr(builtins, "bool");
        _string = f.Attr(builtins, "str");
        _device = f.Attr(torch, "device");
        nint exists = f.Attr(builtins, "hasattr");
        foreach (var (name, overload) in AtenOperations.FileSignatures)
        {
            if (Frame.Int64(f.Call(exists, aten, f.String(name))) == 0) continue;
            var packet = f.Attr(aten, name);
            string member = overload.Length == 0 ? "default" : overload;
            if (Frame.Int64(f.Call(exists, packet, f.String(member))) != 0)
                _bindings.Add(f.Attr(packet, member), AtenOperations.Resolve(name, overload) ?? throw Invalid());
        }
    }

    // The calling frame owns arguments for the entire lease. No Python address is cached beyond it.
    internal IDisposable Enter(nint arguments)
    {
        if (_active != null || arguments == 0) throw Invalid();
        return _active = new(this, arguments);
    }

    private sealed class Lease(SessionFiles owner, nint arguments) : IDisposable
    {
        internal readonly nint Arguments = arguments;
        internal readonly TensorFiles Files = new();
        internal readonly HashSet<int> Mounted = [];
        public void Dispose()
        {
            if (ReferenceEquals(owner._active, this)) owner._active = null;
        }
    }

    internal bool TryCall(Frame f, nint target, nint args, nint kwargs, CancellationToken token, out nint result)
    {
        result = 0;
        if (!_bindings.TryGetValue(target, out var schema)) return false;
        result = Execute(f, schema, args, kwargs, token);
        return true;
    }

    internal nint Execute(Frame f, LibrarySchema schema, nint args, nint kwargs, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var scope = _active ?? throw Invalid();
        var command = AtenOperations.FileCommand(schema) ?? throw Invalid();
        int count = Frame.Count(args), named = Frame.Count(kwargs);
        if (count > schema.Attributes.Length || count + named > schema.Attributes.Length + schema.Inputs.Length)
            throw Invalid();
        string? filename = null;
        int size = 0;
        nint dtype = 0, tensor = 0;
        foreach (var formal in schema.Attributes)
        {
            int index = formal.Position ?? throw Invalid();
            nint value = PyDict_GetItemString(kwargs, formal.Name);
            if (index < count)
            {
                if (formal.KeywordOnly || value != 0) throw Invalid();
                value = f.Item(args, index);
            }
            else if (value != 0) named--;
            else if (formal.HasDefault) continue;
            else throw Invalid();
            if (formal.Nullable && value == _none) continue;
            switch (formal.Name)
            {
                case "filename" when f.Type(value) == _string: filename = Frame.Text(value, 104); break;
                case "item": tensor = value; break;
                case "size" when f.Type(value) == _integer: size = Frame.Int32(value); break;
                case "dtype": dtype = value; break;
                case "shared" or "pin_memory" when f.Type(value) == _boolean && Frame.Int64(value) == 0: break;
                case "layout" when value == f.Attr(_torch, "strided"): break;
                case "device" when f.Type(value) == _device && Frame.Name(f.Attr(value, "type")) == "cpu": break;
                case "device" when f.Type(value) == _string && Frame.Name(value) == "cpu": break;
                default: throw Invalid();
            }
        }
        if (command == TensorFileCommand.ReadIntoTensor)
        {
            tensor = PyDict_GetItemString(kwargs, "out");
            if (tensor == 0) throw Invalid();
            --named;
        }
        if (named != 0 || filename == null) throw Invalid();
        var codec = new Tensors(f, _torch);
        int budget = FxTensor.MaximumBytes;
        int input = -1;
        int length = Frame.Count(scope.Arguments);
        if (length > 64) throw Invalid();
        for (int i = 0; i < length; ++i)
            if (filename == $"input{i}.bin") { input = i; break; }
        if (command == TensorFileCommand.SaveTensor)
        {
            if (input >= 0 || !codec.IsTensor(tensor) || PyObject_IsTrue(f.Attr(tensor, "requires_grad")) != 0)
                throw Invalid();
            var value = codec.Read(tensor, ref budget);
            scope.Files.Save(filename, value.Specification(), value.Data, token);
            return _none;
        }
        if (size <= 0) throw Invalid();
        if (input >= 0 && !scope.Mounted.Contains(input))
        {
            var source = codec.Read(f.Item(scope.Arguments, input), ref budget);
            if (source.Specification().IsAffineQuantized) throw Invalid();
            scope.Files.AddInput(filename, source.Data);
            scope.Mounted.Add(input);
        }
        if (command == TensorFileCommand.ReadIntoTensor)
        {
            if (!codec.IsTensor(tensor) || PyObject_IsTrue(f.Attr(tensor, "requires_grad")) != 0) throw Invalid();
            var output = codec.Read(tensor, ref budget);
            if (output.Shape is not [var elements] || elements != size || output.Specification().IsAffineQuantized)
                throw Invalid();
            scope.Files.ReadInto(filename, output.Specification().Type, size, output.Data, token);
            // Preserve identity, views and the framework's mutation counter.
            return f.Invoke(tensor, "copy_", codec.Write(output));
        }
        var element = codec.Element(dtype != 0 ? dtype : f.Invoke(_torch, "get_default_dtype"));
        var spec = FxTensor.Specification(element, [size]);
        if (spec.IsAffineQuantized || spec.Bytes > budget) throw Invalid();
        byte[] bytes = scope.Files.Read(filename, spec.Type, size, token);
        return codec.Write(new(element, [size], bytes));
    }

    private static NotSupportedException Invalid() => new("Expected a private tensor file and a dense CPU tensor.");
}
