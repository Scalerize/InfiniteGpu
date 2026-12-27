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
public sealed unsafe class PyTorchSession : IDisposable
{
    private static PyTorchSession? _active;
    private static int _started;
    private readonly int _owner = Environment.CurrentManagedThreadId;
    private readonly Frame _lifetime = new();
    private readonly IFxExecutor _executor;
    private readonly CancellationToken _token;
    private readonly List<FxPlan> _plans = [];
    private readonly nint _torch;
    private readonly nint _compiled;
    private ExceptionDispatchInfo? _failure;
    private Method* _compileMethod;
    private Method* _executeMethod;
    private bool _executing;
    private bool _disposed;

    public int CompilationCount => _plans.Count;

    public PyTorchSession(string verifiedImage, string modelFile, ReadOnlySpan<byte> approvedSha256,
        IFxExecutor executor, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(executor);
        ct.ThrowIfCancellationRequested();
        AppContainerToken.RequireCurrent();
        if (!Path.IsPathFullyQualified(modelFile) || Path.GetFileName(modelFile) != "model.py" ||
            (File.GetAttributes(modelFile) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Expected a staged local module.");
        using var source = File.Open(modelFile, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (source.Length is < 1 or > 1 << 20 ||
            !CryptographicOperations.FixedTimeEquals(SHA256.HashData(source), approvedSha256))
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
            _torch = f.Import("torch");
            if (Frame.Name(f.Attr(_torch, "__version__")) != "2.10.0+cpu")
                throw new NotSupportedException("Unsupported PyTorch build.");
            f.Invoke(_torch, "set_grad_enabled", f.Boolean(false));

            var util = f.Import("importlib.util");
            var spec = f.Invoke(util, "spec_from_file_location", f.String("approved_model"), f.String(modelFile));
            var module = f.Invoke(util, "module_from_spec", spec);
            f.Invoke(f.Attr(spec, "loader"), "exec_module", module);
            var model = f.Invoke(f.Invoke(module, "build"), "eval");
            _compileMethod = Define("compile_region", &Compile);
            _executeMethod = Define("execute_region", &Execute);
            var compiler = f.Own(PyCFunction_NewEx((nint)_compileMethod, 0, 0));
            _compiled = f.CallNamed(f.Attr(_torch, "compile"), model, ("backend", compiler),
                ("fullgraph", f.Boolean(false)), ("dynamic", f.Boolean(true)));
        }
        catch { Dispose(); throw; }
    }

    public IReadOnlyList<FxTensor> Invoke(IReadOnlyList<FxTensor> inputs)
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
            nint value = frame.Call(_compiled, args);
            _failure?.Throw();
            _token.ThrowIfCancellationRequested();
            var result = new List<FxTensor>();
            budget = FxTensor.MaximumBytes;
            if (frame.Type(value) == frame.Attr(frame.Import("builtins"), "tuple"))
            {
                foreach (var item in frame.Items(value, 64)) result.Add(codec.Read(item, ref budget));
            }
            else result.Add(codec.Read(value, ref budget));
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

    private static nint Dispatch(nint args, nint self)
    {
        var session = _active;
        try
        {
            if (session == null || !session._executing) throw new InvalidOperationException();
            session.RequireOwner();
            session._failure?.Throw();
            using var frame = new Frame();
            if (self != 0) return session.Run(frame, args, Frame.Int32(self));
            if (session._plans.Count >= 128 || Frame.Count(args) != 2)
                throw new InvalidDataException("Unexpected Dynamo compilation.");
            int id = session._plans.Count;
            var plan = FxCompiler.Read(frame, id, frame.Item(args, 0));
            session._plans.Add(plan);
            var callable = PyCFunction_NewEx((nint)session._executeMethod, frame.Integer(id), 0);
            return callable == 0 ? throw Frame.Failed() : callable;
        }
        catch (Exception error)
        {
            if (session != null) session._failure ??= ExceptionDispatchInfo.Capture(error);
            PyErr_SetString(RuntimeError, "FX delegation failed.");
            return 0;
        }
    }

    private nint Run(Frame frame, nint args, int id)
    {
        var plan = _plans[id];
        if (Frame.Count(args) != plan.ArgumentCount || PyObject_IsTrue(frame.Invoke(_torch, "is_grad_enabled")) != 0)
            throw new NotSupportedException("Expected an inference-only invocation.");
        var codec = new Tensors(frame, _torch);
        int remaining = FxTensor.MaximumBytes;
        var inputs = new FxTensor[plan.TensorArguments.Length];
        for (int i = 0; i < inputs.Length; ++i)
            inputs[i] = codec.Read(frame.Item(args, plan.TensorArguments[i]), ref remaining);
        var shapes = plan.InferShapes(inputs);
        IReadOnlyList<FxTensor> outputs;
        nint thread = PyEval_SaveThread();
        try { outputs = _executor.Execute(plan.Region, inputs, _token); }
        finally { PyEval_RestoreThread(thread); }
        _token.ThrowIfCancellationRequested();
        plan.CheckResults(shapes, outputs);
        var results = outputs.Select(codec.Write).ToArray();
        return Frame.Retain(plan.TupleResult ? frame.Tuple(results) : results[0]);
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
        if (status != 0) throw new InvalidOperationException("Interpreter shutdown failed.");

        static void Release(Method* method)
        {
            if (method == null) return;
            Marshal.FreeCoTaskMem(method->Name);
            NativeMemory.Free(method);
        }
    }
}
