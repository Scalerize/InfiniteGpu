using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime;
using static InfiniteGPU.PythonBridge.CPython.Api;

namespace InfiniteGPU.PythonBridge;

/// <summary>Bind only the exact native commands exposed by the verified runtime. These are storage
/// and driver effects owned by the sender, never a request to execute a tensor model locally.</summary>
internal sealed class SessionDevices
{
    private readonly Dictionary<nint, LibrarySchema> _bindings = [];
    private readonly nint _torch, _aten, _integer, _none;

    internal SessionDevices(Frame f, nint torch, nint aten, nint builtins)
    {
        _torch = torch;
        _aten = aten;
        _integer = f.Attr(builtins, "int");
        _none = f.Attr(builtins, "None");
        nint exists = f.Attr(builtins, "hasattr");
        foreach (var (name, overload) in AtenOperations.ResourceSignatures)
        {
            if (Frame.Int64(f.Call(exists, aten, f.String(name))) == 0) continue;
            var packet = f.Attr(aten, name);
            string member = overload.Length == 0 ? "default" : overload;
            if (Frame.Int64(f.Call(exists, packet, f.String(member))) != 0)
                _bindings.Add(f.Attr(packet, member), AtenOperations.Resolve(name, overload) ?? throw Invalid());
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
        var command = AtenOperations.ResourceCommand(schema) ?? throw Invalid();
        int count = Frame.Count(args), named = Frame.Count(kwargs);
        int expected = schema.Inputs.Length + schema.Attributes.Length;
        if (count > expected || count + named > expected) throw Invalid();
        if (schema.Inputs.Length == 0)
        {
            var devicePort = Argument(0, "device_index");
            if (f.Type(devicePort) != _integer) throw Invalid();
            int device = Frame.Int32(devicePort);
            long? capacity = null;
            if (command == AcceleratorResource.ChangePlanCapacity)
            {
                var value = Argument(1, "max_size");
                if (f.Type(value) != _integer) throw Invalid();
                capacity = Frame.Int64(value);
            }
            if (named != 0 || device < 0 || capacity is < 0 or > int.MaxValue) throw Invalid();
            var cuda = f.Attr(_torch, "cuda");
            if (!Flag(f.Invoke(cuda, "is_available")) || device >= Frame.Int32(f.Invoke(cuda, "device_count")))
                throw Unavailable();
            var backend = f.Attr(f.Attr(_torch, "backends"), "cuda");
            var cache = new PlanCache(f, f.Item(f.Attr(backend, "cufft_plan_cache"), device), device);
            long? valueRead = AcceleratorResources.Plans(command, device, cache, capacity, token);
            return valueRead.HasValue ? f.Own(PyLong_FromLongLong(valueRead.Value)) : _none;
        }
        nint input = Argument(0, schema.Inputs[0].Name);
        nint? other = null;
        switch (command)
        {
            case AcceleratorResource.PinIfNeeded or AcceleratorResource.PinCopy or AcceleratorResource.PinInto:
                if (Argument(1, "device", optional: true) != _none) throw Invalid();
                if (command == AcceleratorResource.PinInto)
                    other = Argument(2, "out", keywordOnly: true);
                break;
            case AcceleratorResource.PropagateXla: other = Argument(1, "output"); break;
            case AcceleratorResource.RecordStream: other = Argument(1, "s"); break;
        }
        if (named != 0) throw Invalid();
        return AcceleratorResources.Apply(command, new MemoryOwner(f, _torch, _aten), input, other,
            FxTensor.MaximumBytes, token) ?? _none;

        nint Argument(int index, string name, bool optional = false, bool keywordOnly = false)
        {
            nint kw = PyDict_GetItemString(kwargs, name);
            if (index < count)
            {
                if (kw != 0 || keywordOnly) throw Invalid();
                return f.Item(args, index);
            }
            if (kw == 0) return optional ? _none : throw Invalid();
            --named;
            return kw;
        }
    }

    private sealed class PlanCache(Frame frame, nint handle, int device) : ICudaPlanCache
    {
        public int Device => device;
        public long Count => Frame.Int64(frame.Attr(handle, "size"));
        public long Capacity
        {
            get => Frame.Int64(frame.Attr(handle, "max_size"));
            set => Frame.Set(handle, "max_size", frame.Own(PyLong_FromLongLong(value)));
        }
        public void Clear() => frame.Invoke(handle, "clear");
    }

    private sealed class MemoryOwner(Frame frame, nint torch, nint aten) : IDeviceMemory<nint>
    {
        public TensorStorage Describe(nint tensor)
        {
            if (frame.Type(tensor) != frame.Attr(torch, "Tensor") ||
                frame.Attr(tensor, "layout") != frame.Attr(torch, "strided") ||
                !Flag(frame.Invoke(tensor, "is_contiguous")) || Flag(frame.Attr(tensor, "requires_grad")))
                throw Invalid();
            var device = frame.Attr(tensor, "device");
            var where = Frame.Name(frame.Attr(device, "type")) switch
            {
                "cpu" => MemoryLocation.Cpu,
                "cuda" => MemoryLocation.Cuda,
                "xla" => MemoryLocation.Xla,
                _ => throw Unavailable()
            };
            long bytes = checked(Frame.Int64(frame.Invoke(tensor, "numel")) *
                Frame.Int64(frame.Invoke(tensor, "element_size")));
            return new(where, where == MemoryLocation.Cuda ? Frame.Int32(frame.Attr(device, "index")) : -1,
                bytes, where == MemoryLocation.Cpu && Flag(frame.Invoke(tensor, "is_pinned")));
        }

        public int? CurrentCudaDevice
        {
            get
            {
                var cuda = frame.Attr(torch, "cuda");
                return Flag(frame.Invoke(cuda, "is_available")) ? Frame.Int32(frame.Invoke(cuda, "current_device")) : null;
            }
        }

        public bool SupportsPinning => Flag(frame.Invoke(frame.Attr(torch, "accelerator"), "is_available"));

        public nint ToCuda(nint tensor, int device) => frame.Invoke(tensor, "cuda", frame.Integer(device));

        public nint Pin(nint tensor, nint? destination)
        {
            if (destination.HasValue) return frame.Invoke(destination.Value, "copy_", tensor);
            return frame.Call(frame.Attr(frame.Attr(aten, "_pin_memory"), "default"), tensor);
        }

        public bool SameLayout(nint first, nint second)
        {
            if (frame.Attr(first, "dtype") != frame.Attr(second, "dtype")) return false;
            return Dimensions(first, "size").SequenceEqual(Dimensions(second, "size")) &&
                   Dimensions(first, "stride").SequenceEqual(Dimensions(second, "stride"));

            long[] Dimensions(nint tensor, string name) =>
                [.. frame.Items(frame.Invoke(tensor, name), 8).Select(Frame.Int64)];
        }

        public int StreamDevice(nint stream)
        {
            if (frame.Type(stream) != frame.Attr(torch, "Stream") &&
                frame.Type(stream) != frame.Attr(frame.Attr(torch, "cuda"), "Stream")) throw Invalid();
            var device = frame.Attr(stream, "device");
            if (Frame.Name(frame.Attr(device, "type")) != "cuda") throw Unavailable();
            return Frame.Int32(frame.Attr(device, "index"));
        }

        public void Record(nint tensor, nint stream) => frame.Invoke(tensor, "record_stream", stream);
        public void PropagateXla(nint input, nint output) =>
            frame.Call(frame.Attr(frame.Attr(aten, "_propagate_xla_data"), "default"), input, output);
    }

    private static bool Flag(nint value) => PyObject_IsTrue(value) switch
    {
        0 => false, 1 => true, _ => throw Frame.Failed()
    };

    private static NotSupportedException Invalid() => new("Unsupported device command or tensor layout.");
    private static NotSupportedException Unavailable() => new("The requested resource is not available in this session.");
}
