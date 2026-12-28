using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using InfiniteGPU.Desktop.Services;
using InfiniteGPU.PythonBridge.CPython;
using static InfiniteGPU.PythonBridge.CPython.Api;

namespace InfiniteGPU.PythonBridge;

/// <summary>
/// Single-owner, one-interpreter lifetime. The trusted launcher stages the capture
/// image and approved model before the capability-free worker starts.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed unsafe partial class PyTorchSession : IDisposable
{
    private static PyTorchSession? _active;
    private static int _started;
    private readonly int _owner = Environment.CurrentManagedThreadId;
    private readonly Frame _lifetime = new();
    private readonly IFxExecutor _executor;
    private readonly CancellationToken _token;
    private readonly FxPlanStore _plans = new();
    private readonly FxCompiler _compiler;
    private readonly nint _torch;
    private readonly nint _compiled;
    private ExceptionDispatchInfo? _failure;
    private Method* _compileMethod;
    private Method* _executeMethod;
    private bool _executing;
    private bool _disposed;

    public int CompilationCount => _plans.Count;

    internal PyTorchSession(string verifiedImage, string modelFile, ReadOnlySpan<byte> approvedSha256,
        IFxExecutor executor, CancellationToken ct, Func<Frame, nint>? preprocessor = null)
        : this(verifiedImage, modelFile, approvedSha256, executor, ct, false, preprocessor) { }

    private PyTorchSession(string verifiedImage, string modelFile, ReadOnlySpan<byte> approvedSha256,
        IFxExecutor executor, CancellationToken ct, bool desktop, Func<Frame, nint>? preprocessor = null)
    {
        ArgumentNullException.ThrowIfNull(executor);
        ct.ThrowIfCancellationRequested();
        AppContainerToken.RequireCurrent();
        if (!Path.IsPathFullyQualified(modelFile) || Path.GetFileName(modelFile) != "model.py" ||
            (File.GetAttributes(modelFile) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Expected a staged local module.");
        using var source = File.Open(modelFile, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (source.Length is < 1 or > 1 << 20)
            throw new InvalidDataException("Invalid local module size.");
        var approved = new byte[checked((int)source.Length)];
        source.ReadExactly(approved);
        if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(approved), approvedSha256))
            throw new InvalidDataException("The selected module does not match the approval.");
        if (Interlocked.Exchange(ref _started, 1) != 0)
            throw new InvalidOperationException("Each module must have a fresh worker.");
        _executor = executor;
        _token = ct;
        Api.Initialize(verifiedImage);
        _active = this;
        try
        {
            var f = _lifetime;
            var flags = f.Attr(f.Import("sys"), "flags");
            if (Frame.Int32(f.Attr(flags, "isolated")) != 1 || Frame.Int32(f.Attr(flags, "dont_write_bytecode")) != 1)
                throw new InvalidOperationException("Unsafe interpreter configuration.");
            if (desktop) ConfigureDesktop(f, verifiedImage, approvedSha256);
            _torch = f.Import("torch");
            if (Frame.Name(f.Attr(_torch, "__version__")) != "2.10.0+cpu")
                throw new NotSupportedException("Unsupported PyTorch build.");
            f.Invoke(_torch, "set_grad_enabled", f.Boolean(false));
            // Guard ordinary module attributes (e.g. LayerNorm epsilon) as constants. The
            // pinned Dynamo build otherwise lifts a float to a CPU Float64 tensor + item().
            // Tensor dimensions remain dynamic. A changed scalar must retrace the region.
            var dynamo = f.Import("torch._dynamo.config");
            Frame.Set(dynamo, "specialize_float", f.Boolean(true));
            _compiler = new FxCompiler(f, _torch);
            _compileMethod = Define("compile_region", &Compile);
            _executeMethod = Define("execute_region", &Execute);
            InitializeDispatch(f);
            if (desktop) return;

            var util = f.Import("importlib.util");
            var spec = f.Invoke(util, "spec_from_file_location", f.String("approved_model"), f.String(modelFile));
            var module = f.Invoke(util, "module_from_spec", spec);
            // Compile only the bytes the user approved. Importing by filename would
            // let Python reuse a pre-existing, unverified bytecode cache.
            if (PyDict_SetItemString(f.Attr(f.Import("sys"), "modules"), "approved_model", module) != 0)
                throw Frame.Failed();
            var code = f.Invoke(f.Attr(spec, "loader"), "source_to_code", f.Bytes(approved), f.String(modelFile));
            f.Invoke(f.Import("builtins"), "exec", code, f.Attr(module, "__dict__"));
            var model = f.Invoke(f.Invoke(module, "build"), "eval");
            _compiled = CompileModel(f, model);
            // An in-process test can prefix a standard module. Compile it independently:
            // a dynamic graph break in the approved program must not skip the prefix.
            if (preprocessor != null)
            {
                var encoder = CompileModel(f, f.Invoke(preprocessor(f), "eval"), fullGraph: true);
                _compiled = f.Invoke(f.Invoke(f.Attr(_torch, "nn"), "Sequential", encoder, _compiled), "eval");
            }
        }
        catch { Dispose(); throw; }
    }

    private nint CompileModel(Frame f, nint model, bool fullGraph = false)
    {
        var compiler = f.Own(PyCFunction_NewEx((nint)_compileMethod, 0, 0));
        return f.CallNamed(f.Attr(_torch, "compile"), model, ("backend", compiler),
            ("fullgraph", f.Boolean(fullGraph)), ("dynamic", f.Boolean(true)));
    }

    public IReadOnlyList<FxTensor> Invoke(IReadOnlyList<FxTensor> inputs, IReadOnlyList<string>? outputNames = null)
    {
        RequireOwner();
        _failure?.Throw();
        if (_executing || inputs.Count is < 1 or > 64) throw new InvalidOperationException("Invalid invocation.");
        _executing = true;
        try
        {
            using var frame = new Frame();
            var codec = new Tensors(frame, _torch);
            var args = new nint[inputs.Count];
            int budget = FxTensor.MaximumBytes;
            for (int i = 0; i < inputs.Count; i++)
            {
                if (inputs[i].Data.Length > budget) throw new InvalidDataException("FX argument budget exceeded.");
                budget -= inputs[i].Data.Length;
                args[i] = codec.Write(inputs[i]);
            }
            var arguments = frame.Tuple(args);
            using var files = _files.Enter(arguments);
            nint value = InvokeModel(frame, _compiled, arguments);
            _failure?.Throw();
            _token.ThrowIfCancellationRequested();
            var result = new List<FxTensor>();
            budget = FxTensor.MaximumBytes;
            var builtins = frame.Import("builtins");
            if (frame.Type(value) == frame.Attr(builtins, "dict"))
            {
                if (outputNames is not { Count: > 0 and <= 64 } || outputNames.Count != Frame.Count(value) ||
                    outputNames.Distinct(StringComparer.Ordinal).Count() != outputNames.Count)
                    throw new InvalidDataException("Expected named outputs for the approved dictionary.");
                foreach (string key in outputNames)
                {
                    if (string.IsNullOrEmpty(key) || key.Length > 256 || key.Contains('\0'))
                        throw new InvalidDataException("Invalid output name.");
                    nint output = PyDict_GetItemString(value, key);
                    if (output == 0) throw new InvalidDataException("Missing named output.");
                    result.Add(codec.Read(output, ref budget));
                }
            }
            else if (frame.Type(value) == frame.Attr(builtins, "tuple"))
            {
                foreach (var item in frame.Items(value, 64)) result.Add(codec.Read(item, ref budget));
            }
            else result.Add(codec.Read(value, ref budget));
            if (outputNames != null && outputNames.Count != result.Count)
                throw new InvalidDataException("Incorrect output count.");
            return result;
        }
        catch when (_failure != null) { _failure.Throw(); throw; }
        finally { _executing = false; }
    }

    private void RequireOwner()
    {
        if (Environment.CurrentManagedThreadId != _owner)
            throw new InvalidOperationException("Only the Python owner thread may enter the bridge.");
        ObjectDisposedException.ThrowIf(_disposed, this);
        _token.ThrowIfCancellationRequested();
    }

    private static Method* Define(string name, delegate* unmanaged[Cdecl]<nint, nint, nint> callback)
    {
        var method = (Method*)NativeMemory.AllocZeroed((nuint)sizeof(Method));
        method->Name = Marshal.StringToCoTaskMemUTF8(name);
        method->Flags = 1; // METH_VARARGS
        method->Function = callback;
        return method;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static nint Compile(nint self, nint args) => Dispatch(args, 0);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static nint Execute(nint self, nint args) => Dispatch(args, self);

    private static nint Dispatch(nint args, nint self, bool desktop = false, GradientPhase phase = GradientPhase.None)
    {
        var session = _active;
        try
        {
            if (session == null || !session._executing) throw new InvalidOperationException();
            session.RequireOwner();
            session._failure?.Throw();
            using var frame = new Frame();
            if (desktop) return session.RunModule(frame, args);
            if (phase != GradientPhase.None || self != 0)
            {
                // This is a trusted compiled callback. Remove dispatch modes for the
                // CPU views used by the codec, then restore them before model code runs.
                var scope = frame.Call(session._disableModes);
                frame.Invoke(scope, "__enter__");
                try
                {
                    if (phase != GradientPhase.None)
                        return session.Differentiate(frame, args, session._plans[Frame.Int32(self)], phase);
                    return session.Run(frame, args, session.ResolvePlan(frame, args, self));
                }
                finally { frame.Invoke(scope, "__exit__", session._none, session._none, session._none); }
            }
            if (Frame.Count(args) != 2)
                throw new InvalidDataException("Unexpected Dynamo compilation.");
            nint source = frame.Item(args, 0);
            nint key = session.BindPlan(frame, source, frame.Item(args, 1));
            if (session._observed != 0) session.Record(frame, source);
            var callable = PyCFunction_NewEx((nint)session._executeMethod, key, 0);
            return callable == 0 ? throw Frame.Failed() : callable;
        }
        catch (Exception error)
        {
            if (session != null) session._failure ??= ExceptionDispatchInfo.Capture(error);
            PyErr_SetString(RuntimeError, "FX delegation failed.");
            return 0;
        }
    }

    internal nint BindPlan(Frame frame, nint module, nint examples)
    {
        _token.ThrowIfCancellationRequested();
        var plan = _compiler.TryRead(frame, _plans.NextId, module, _token, examples);
        if (plan == null)
        {
            // The compiled callback owns the Python graph. No borrowed pointer survives
            // this native callback in the C# cache.
            var observations = Runtime.EnvironmentRead.None;
            var inspect = _compiler.Properties.Inspections(frame, module, _token,
                target => observations |= _compiler.Scalars.Dependency(target), _compiler.Scalars);
            return frame.Tuple([frame.Integer(_plans.RegisterSource(inspect, observations)), module]);
        }
        _plans.Add(plan, _token);
        return frame.Integer(plan.Region.Id);
    }

    internal FxPlan ResolvePlan(Frame frame, nint args, nint key)
    {
        if (!_compiler.IsDeferred(frame, key)) return _plans[Frame.Int32(key)];
        int source = Frame.Int32(frame.Item(key, 0));
        var live = new FxArguments(frame, _torch, args, _compiler.Scalars, _token,
            _plans.Inspection(source), _plans.Observations(source));
        int id = _plans.Specialize(source, live.Signature, next =>
            _compiler.TryRead(frame, next, frame.Item(key, 1), _token, live: live)
            ?? throw new InvalidDataException("A dynamic FX program has no concrete layout."), _token);
        return _plans[id];
    }

    private nint Run(Frame frame, nint args, FxPlan plan)
    {
        if (Frame.Count(args) != plan.ArgumentCount)
            throw new NotSupportedException("Unexpected FX arguments.");
        if (_differentiating && plan.Region.Steps.Any(s => s.Call?.Resolve().WritesState == true))
            throw new NotSupportedException("In-place operations are unavailable during gradient recording.");
        // Same private destination as ConfigureDesktop. Both host streams carry binary IPC.
        plan.EmitPrefix(TextWriter.Null, TextWriter.Null);
        if (PyObject_IsTrue(frame.Invoke(_torch, "is_grad_enabled")) != 0)
        {
            if (!_differentiating) throw new NotSupportedException("Unexpected gradient recording.");
            if (!plan.Region.Outputs.All(i => plan.Region.Steps[i - plan.Region.InputCount].Op is
                FxOp.Greater or FxOp.Equal or FxOp.Less or FxOp.LessOrEqual or FxOp.GreaterOrEqual or FxOp.IsNaN))
                return ApplyGradientFunction(frame, plan, args);
        }
        var codec = new Tensors(frame, _torch);
        int remaining = FxTensor.MaximumBytes;
        var inputs = new FxTensor[plan.TensorArguments.Length];
        for (int i = 0; i < inputs.Length; ++i)
            inputs[i] = codec.Read(frame.Item(args, plan.TensorArguments[i]), ref remaining);
        var outputs = DelegateRegion(plan.Region, inputs);
        var results = outputs.Select((tensor, i) =>
            FxDimensions.Restore(frame, codec.Write(tensor), plan.OutputNames?[i])).ToArray();
        return Frame.Retain(plan.TupleResult ? frame.Tuple(results) : results[0]);
    }

    private IReadOnlyList<FxTensor> DelegateRegion(FxRegion region, FxTensor[] inputs, FxRegion? savedFor = null)
    {
        if (region.Steps.Any(FxSampling.IsDraw))
        {
            if (_differentiating || savedFor != null)
                throw new NotSupportedException("Random tensor production is inference-only.");
            return FxSampling.Execute(_torch, region, inputs, _executor, _token, _controls.Dropout);
        }
        var binding = FxBinding.ForExecution(region, inputs, FxBinding.DesktopRegionBytes, _differentiating, _token);
        if (savedFor != null) FxGradients.CheckBackwardBudget(savedFor, binding);
        return ExecuteBound(region, inputs, binding, _executor, _token);
    }

    internal static IReadOnlyList<FxTensor> ExecuteBound(FxRegion region, FxTensor[] inputs, FxBinding binding,
        IFxExecutor executor, CancellationToken token)
    {
        IReadOnlyList<FxTensor> outputs;
        nint thread = PyEval_SaveThread();
        try { outputs = executor.Execute(region, inputs, token); }
        finally { PyEval_RestoreThread(thread); }
        token.ThrowIfCancellationRequested();
        binding.ValidateOutputs(outputs);
        return binding.ForInterpreter(outputs);
    }

    public void Dispose()
    {
        if (_disposed) return;
        if (_executing || Environment.CurrentManagedThreadId != _owner)
            throw new InvalidOperationException("Close the interpreter on its idle owner thread.");
        _disposed = true;
        _active = null;
        _lifetime.Dispose();
        int status = Py_FinalizeEx();
        Release(_compileMethod);
        Release(_executeMethod);
        Release(_moduleMethod);
        Release(_dispatchMethod);
        Release(_forwardMethod);
        Release(_backwardMethod);
        if (status != 0) throw new InvalidOperationException("Interpreter shutdown failed.");

        static void Release(Method* method)
        {
            if (method == null) return;
            Marshal.FreeCoTaskMem(method->Name);
            NativeMemory.Free(method);
        }
    }
}
