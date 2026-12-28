using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge.CPython;
using static InfiniteGPU.PythonBridge.CPython.Api;

namespace InfiniteGPU.PythonBridge;

public sealed unsafe partial class PyTorchSession
{
    private Method* _dispatchMethod;
    private nint _dispatchMode, _detach, _scalar, _none;
    private nint _disableModes;
    private SessionControls _controls = null!;
    private SessionFiles _files = null!;
    private SessionDevices _devices = null!;
    private int _eagerCalls;
    private bool _requiresEagerBackward;
    private bool _dispatchingBackward;

    // Dynamo can break before a data-dependent branch or an explicitly uncompiled
    // helper. ATen operations in those frames must still reach the same C# broker.
    private void InitializeDispatch(Frame f)
    {
        nint builtins = f.Import("builtins");
        nint attributes = f.Own(PyDict_New());
        _dispatchMethod = Define("delegate_operation", &DispatchOperation);
        // This is the mode hook provided by PyTorch 2.10. Dynamo keeps compiling
        // normally, without routing its own symbolic tracing through our callback.
        Set("ignore_compile_internals", f.Invoke(f.Import("functools"), "partial", f.Attr(builtins, "bool"), f.Boolean(true)));
        var basis = f.Attr(f.Import("torch.utils._python_dispatch"), "TorchDispatchMode");
        var type = f.Invoke(builtins, "type", f.String("InfiniteGPUDispatch"), f.Tuple([basis]), attributes);
        _dispatchMode = f.Call(type);
        // PyTorch checks method.__self__ against the active mode instance.
        Frame.Set(_dispatchMode, "__torch_dispatch__",
            f.Own(PyCFunction_NewEx((nint)_dispatchMethod, _dispatchMode, 0)));
        _disableModes = f.Attr(f.Import("torch.utils._python_dispatch"), "_disable_current_modes");
        var aten = f.Attr(f.Attr(_torch, "ops"), "aten");
        _controls = new(f, _torch, aten, builtins);
        _files = new(f, _torch, aten, builtins);
        _devices = new(f, _torch, aten, builtins);
        _detach = f.Attr(f.Attr(aten, "detach"), "default");
        _scalar = f.Attr(f.Attr(aten, "_local_scalar_dense"), "default");
        _none = f.Attr(builtins, "None");

        void Set(string name, nint value)
        {
            if (PyDict_SetItemString(attributes, name, f.Invoke(builtins, "staticmethod", value)) != 0)
                throw Frame.Failed();
        }
    }

    private nint EvaluateGradients(Frame frame, nint objective, nint arguments, nint values)
    {
        if (!_requiresEagerBackward)
            return frame.Invoke(objective, "evaluate", arguments, values);

        // Autograd schedules the reverse pass. Its tensor operations must go
        // through exactly the same dispatch and validation as the forward pass.
        var evaluate = frame.Attr(objective, "evaluate");
        _dispatchingBackward = true;
        try { return InvokeModel(frame, evaluate, frame.Tuple([arguments, values])); }
        finally { _dispatchingBackward = false; }
    }

    private nint InvokeModel(Frame frame, nint module, nint args)
    {
        frame.Invoke(_dispatchMode, "__enter__");
        try { return frame.Own(PyObject_Call(module, args, 0)); }
        finally { frame.Invoke(_dispatchMode, "__exit__", _none, _none, _none); }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static nint DispatchOperation(nint self, nint args)
    {
        var session = _active;
        try
        {
            if (session == null || self != session._dispatchMode || !session._executing) throw new InvalidOperationException();
            session.RequireOwner();
            session._failure?.Throw();
            using var f = new Frame();
            return session.InvokeOperation(f, args);
        }
        catch (Exception error)
        {
            if (session != null) session._failure ??= ExceptionDispatchInfo.Capture(error);
            PyErr_SetString(RuntimeError, "ATen delegation failed.");
            return 0;
        }
    }

    private nint InvokeOperation(Frame f, nint packed)
    {
        var countArgs = Frame.Count(packed);
        if (countArgs is not (3 or 4)) throw new NotSupportedException("Unexpected dispatch arguments.");
        nint target = f.Item(packed, 0), args = f.Item(packed, 2);
        nint kwargs = countArgs == 4 ? f.Item(packed, 3) : _none;
        if (kwargs == _none) kwargs = f.Own(PyDict_New());
        if (_compiler.Scalars.ReadDiagnostic(f, target, args, kwargs) is { } diagnostic)
        {
            diagnostic.Emit(TextWriter.Null, TextWriter.Null);
            return Frame.Retain(_none);
        }
        if (_compiler.Scalars.TryCall(f, target, args, kwargs, out var scalar))
            return Frame.Retain(scalar);
        if (_controls.TryCall(f, target, args, kwargs, out var state))
            return Frame.Retain(state);
        if (_files.TryCall(f, target, args, kwargs, _token, out var fileValue))
            return Frame.Retain(fileValue);
        if (_devices.TryCall(f, target, args, kwargs, _token, out var resource))
            return Frame.Retain(resource);
        // Detach and a single scalar read are the only local tensor operations
        // needed by Python to inspect the outcome of a delegated decision.
        if (target == _detach || target == _scalar)
            return Frame.Retain(f.Own(PyObject_Call(target, args, kwargs)));

        var slots = new Dictionary<nint, int>();
        var codec = new Tensors(f, _torch);
        var inputs = new List<FxTensor>();
        int budget = FxTensor.MaximumBytes;
        var builtins = f.Import("builtins");
        var tuple = f.Attr(builtins, "tuple");
        var list = f.Attr(builtins, "list");
        foreach (var value in f.Items(args, 64)) Add(value);
        foreach (var value in f.Items(f.Invoke(kwargs, "values"), 64)) Add(value);
        var binding = _compiler.Dispatcher.Read(f, "call_function", target, args, kwargs, slots, out bool valuesOnly);
        if (binding.Call is { } attention && AtenOperations.ProjectsAttention(attention.Name))
            throw new NotSupportedException("A fused attention tuple needs statically selected tensor projections.");
        DimensionNames? names = null;
        if (FxDimensions.Named(binding) is { } named)
        {
            // Eager callers can observe writes and view aliases across calls. Only FX can prove them private.
            if (named.WritesState || named.Name is "align_tensors" or "align_to" or "align_as" or
                "refine_names" or "rename" or "empty" || named.Outputs.Any(port => port.Alias != null))
                throw UnsupportedOperation();
            var dimensions = new FxDimensions();
            foreach (var (tensor, index) in slots)
                dimensions.Remember(index, FxDimensions.Read(f, tensor, inputs[index].Specification().Dimensions.AsSpan()));
            binding = dimensions.Bind(binding, named, out names);
        }
        if (inputs.Count == 0 && binding.Call?.Resolve().Inputs.Length != 0) throw UnsupportedOperation();
        if (binding.Call is { } call && (call.Resolve().WritesState || call.Map != null))
            throw UnsupportedOperation();
        // These are private intermediates of the first-order reverse pass.
        // The wire carries dense values only, so request the matching materialized
        // operation. A view returned by user forward code must still be rejected.
        if (_dispatchingBackward && binding.Call is { Name: "expand" or "view" or "squeeze" or
            "unsqueeze" or "transpose" or "t" or "permute" or "slice" or "select" } view)
            binding = binding with { Call = view with { Name = view.Name + "_copy" } };
        // Keep these one-shot calls in a disjoint range, below the backward phase bit.
        int id = checked((1 << 29) + _eagerCalls);
        int count = inputs.Count;
        FxRegion region;
        if (binding.Call is { } viewList && AtenOperations.IsListView(viewList.Resolve()))
            throw UnsupportedOperation(); // Eager callers could observe aliasing of list elements.
        if (binding.Call is { } optimizerCall && (AtenOperations.IsOptimizer(optimizerCall.Resolve()) ||
            AtenOperations.IsScaling(optimizerCall.Resolve()) || AtenOperations.IsHistogramGrid(optimizerCall.Resolve())))
            throw UnsupportedOperation(); // Nested lists require a static FX projection and a complete alias proof.
        bool affine = binding.Call is { } tensors && AtenOperations.IsAffineList(tensors.Resolve());
        bool coordinates = binding.Call is { } coordinate && AtenOperations.IsCoordinateTuple(coordinate.Resolve());
        bool collection = coordinates || affine || binding.Call is { } source && AtenOperations.IsPartition(source.Resolve());
        if (coordinates)
        {
            int parts = inputs[binding.Call!.Slots[0]].Shape.Length;
            if (parts == 0) throw UnsupportedOperation();
            region = new(id, count, binding.PartitionResults(parts), [.. Enumerable.Range(count, parts)]);
        }
        else if (affine)
        {
            var split = binding.Call!;
            int parts = AtenOperations.AffineListLength(split.Resolve(), split.Slots.Length);
            region = new(id, count, binding.PartitionResults(parts), [.. Enumerable.Range(count, parts)]);
        }
        else if (collection)
        {
            var split = binding.Call!;
            var schema = split.Resolve();
            // The caller can observe aliasing in eager forward. Backward tensors
            // are private to autograd and may be materialized like other views.
            bool copy = !AtenOperations.PartitionCopies(schema);
            if (copy && !_dispatchingBackward || split.Slots.Length != 1) throw UnsupportedOperation();
            int parts = AtenOperations.PartitionCount(schema, inputs[split.Slots[0]].Specification(), split.Arguments);
            var steps = binding.PartitionResults(parts).ToList();
            int first = count;
            if (copy)
            {
                first += parts;
                for (int i = 0; i < parts; ++i)
                    steps.Add(new(FxOp.Aten, count + i, Call: new("clone", "", [count + i], new())));
            }
            region = new(id, count, steps, [.. Enumerable.Range(first, parts)]);
        }
        else region = !valuesOnly && binding.TupleResults() is { } projections
            ? new(id, count, projections, [.. Enumerable.Range(count, projections.Length)])
            : new(id, count, [binding], [count]);
        if (_dispatchingBackward) region = region with { Id = region.BackwardId() };
        var outputs = DelegateRegion(region, inputs.ToArray());
        if (_dispatchingBackward) _backwardCompleted = true;
        _eagerCalls++;
        nint WriteResult(FxTensor item) => FxDimensions.Restore(f, codec.Write(item), names);
        if (binding.Call?.Name == AtenOperations.WeightQuantization)
            return Frame.Retain(codec.WriteWeights(outputs));
        if (collection) return Frame.Retain(f.Call(list, f.Tuple(outputs.Select(WriteResult).ToArray())));
        return Frame.Retain(outputs.Count == 1 ? WriteResult(outputs[0]) : f.Tuple(outputs.Select(WriteResult).ToArray()));

        void Add(nint value)
        {
            var type = f.Type(value);
            if (type == tuple || type == list)
            {
                foreach (var item in f.Items(value, 64)) Tensor(item);
            }
            else Tensor(value);
        }

        void Tensor(nint value)
        {
            if (!codec.IsTensor(value) || !slots.TryAdd(value, inputs.Count)) return;
            if (inputs.Count == 64) throw UnsupportedOperation();
            if (_differentiating && !_dispatchingBackward && !_requiresEagerBackward &&
                PyObject_IsTrue(f.Attr(value, "requires_grad")) == 1 &&
                PyObject_IsTrue(f.Invoke(_torch, "is_grad_enabled")) == 1)
                _requiresEagerBackward = true;
            inputs.Add(codec.Read(value, ref budget));
        }

        static NotSupportedException UnsupportedOperation() =>
            new("This operation outside a compiled region cannot be delegated safely.");
    }
}
