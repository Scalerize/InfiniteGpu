using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime;
using static InfiniteGPU.PythonBridge.CPython.Api;

namespace InfiniteGPU.PythonBridge;

/// <summary>These callbacks execute at the sender under its interpreter lock. Never specialize a write as a constant.</summary>
internal sealed class SessionControls
{
    internal DropoutStream Dropout { get; } = new();
    private readonly Dictionary<nint, LibrarySchema> _bindings = [];
    private readonly nint _generator, _default, _none, _integer, _boolean, _device, _toggle, _enabled;

    internal SessionControls(Frame f, nint torch, nint aten, nint builtins)
    {
        _generator = f.Attr(torch, "Generator");
        _default = f.Attr(torch, "default_generator");
        _none = f.Attr(builtins, "None");
        _integer = f.Attr(builtins, "int");
        _boolean = f.Attr(builtins, "bool");
        _device = f.Attr(torch, "device");
        _toggle = f.Attr(torch, "set_grad_enabled");
        _enabled = f.Attr(torch, "is_grad_enabled");
        nint exists = f.Attr(builtins, "hasattr");
        foreach (var (name, overload) in AtenOperations.ControlSignatures)
        {
            // The pinned wheel exposes some JIT commands as methods only.
            if (Frame.Int64(f.Call(exists, aten, f.String(name))) == 0) continue;
            nint packet = f.Attr(aten, name);
            string member = overload.Length == 0 ? "default" : overload;
            if (Frame.Int64(f.Call(exists, packet, f.String(member))) != 0)
                _bindings.Add(f.Attr(packet, member), AtenOperations.Resolve(name, overload) ?? throw Invalid());
        }
    }

    internal bool TryCall(Frame frame, nint target, nint args, nint kwargs, out nint value)
    {
        value = 0;
        if (!_bindings.TryGetValue(target, out var schema)) return false;
        value = Execute(frame, schema, args, kwargs);
        return true;
    }

    internal void Gradients(Frame f, bool enabled)
    {
        var next = ModelControls.Apply(new(ModelControl.SetGradientMode, Enabled: enabled),
            new(0, 0, Frame.Int64(f.Call(_enabled)) == 1));
        f.Call(_toggle, f.Boolean(next.Gradients));
    }

    internal nint Execute(Frame f, LibrarySchema schema, nint args, nint kwargs)
    {
        var command = AtenOperations.ControlKind(schema) ?? throw Invalid();
        int count = Frame.Count(args), named = Frame.Count(kwargs);
        if (count > schema.Attributes.Length || named > schema.Attributes.Length - count) throw Invalid();
        nint generator = 0;
        long? seed = null;
        bool? gradients = null;
        foreach (var formal in schema.Attributes)
        {
            int index = formal.Position ?? throw Invalid();
            nint item = PyDict_GetItemString(kwargs, formal.Name);
            if (index < count)
            {
                if (formal.KeywordOnly || item != 0) throw Invalid();
                item = f.Item(args, index);
            }
            else if (item != 0) named--;
            else if (formal.HasDefault && formal.Nullable) continue;
            else throw Invalid();
            if (item == _none && formal.Nullable) continue;
            nint type = f.Type(item);
            switch (formal.Name)
            {
                case "self" when type == _generator: generator = item; break;
                case "device" when type == _device && Frame.Name(f.Attr(item, "type")) == "cpu" &&
                    f.Attr(item, "index") == _none: break;
                case "seed" when type == _integer: seed = Frame.Int64(item); break;
                case "val" when type == _boolean: gradients = Frame.Int64(item) == 1; break;
                default: throw Invalid();
            }
        }
        if (named != 0) throw Invalid();
        if (command == ModelControl.SetGradientMode)
        {
            Gradients(f, gradients ?? throw Invalid());
            return _none;
        }
        if (command == ModelControl.CreateGenerator) generator = f.Call(_generator);
        if (command == ModelControl.ResetDefault) generator = _default;
        if (generator == 0 || f.Type(generator) != _generator ||
            Frame.Name(f.Attr(f.Attr(generator, "device"), "type")) != "cpu") throw Invalid();

        ulong before = PyLong_AsUnsignedLongLong(f.Invoke(generator, "initial_seed"));
        if (PyErr_Occurred() != 0) throw Frame.Failed();
        var next = ModelControls.Apply(new(command, seed), new(before, 0, false));
        // Even a reset to the same seed must rewind the stream. Reading the seed must never rewind it.
        if (command != ModelControl.InitialSeed && (command != ModelControl.CreateGenerator || seed.HasValue))
        {
                f.Invoke(generator, "manual_seed", f.Own(PyLong_FromUnsignedLongLong(next.Seed)));
            if (generator == _default) Dropout.Reset(next.Seed);
        }
        return command switch
        {
            ModelControl.CreateGenerator or ModelControl.ResetGenerator => generator,
            ModelControl.ResetDefault => _none,
            ModelControl.NewSeed or ModelControl.InitialSeed => f.Own(PyLong_FromLongLong(unchecked((long)next.Seed))),
            _ => throw Invalid()
        };
    }

    private static NotSupportedException Invalid() => new("Unsupported generator or gradient command.");
}
