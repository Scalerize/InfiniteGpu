using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using InfiniteGPU.PythonBridge.CPython;
using static InfiniteGPU.PythonBridge.CPython.Api;

namespace InfiniteGPU.PythonBridge;

public sealed unsafe partial class PyTorchSession
{
    private Method* _moduleMethod;
    private nint _observed;
    private nint _describe;

    /// <summary>
    /// Preserve the packaged desktop request validator, input binder, audit hook and NPY writer.
    /// Only the execution callback changes, inside a single disposable interpreter.
    /// </summary>
    public static void RunDesktop(string verifiedImage, ReadOnlySpan<byte> approvedSha256,
        IFxExecutor executor, CancellationToken ct, bool gradients = false, bool saveState = false)
    {
        using var session = new PyTorchSession(verifiedImage, Path.Combine(Environment.CurrentDirectory, "model.py"),
            approvedSha256, executor, ct, desktop: true);
        var frame = session._lifetime;
        session._differentiating = gradients;
        session._saveState = saveState && gradients;
        var desktop = frame.Import("desktop");
        var graphs = frame.Import("engine.graphs");
        session._describe = frame.Attr(graphs, "describe");
        session._observed = frame.Invoke(frame.Import("builtins"), "list");
        session._moduleMethod = Define("delegate_module", &RunApproved);
        Frame.Set(graphs, "execute", frame.Own(PyCFunction_NewEx((nint)session._moduleMethod, 0, 0)));
        session._executing = true;
        try
        {
            nint reply = frame.Invoke(desktop, "execute");
            session._failure?.Throw();
            ct.ThrowIfCancellationRequested();
            if ((session.CompilationCount == 0 && session._eagerCalls == 0) || PyDict_GetItemString(reply, "ok") != frame.Boolean(true))
                throw new NotSupportedException("No FX region was delegated.");
            if (session._saveState)
            {
                using var output = new FileStream(Path.Combine("out", "before.safetensors"), FileMode.CreateNew,
                    FileAccess.Write, FileShare.None);
                output.Write(session._initialState ?? throw new InvalidDataException("Missing training state."));
            }
        }
        catch when (session._failure != null) { session._failure.Throw(); throw; }
        finally { session._executing = false; }
    }

    private static void ConfigureDesktop(Frame frame, string image, ReadOnlySpan<byte> digest)
    {
        var sys = frame.Import("sys");
        var builtins = frame.Import("builtins");
        var log = frame.Invoke(builtins, "open", frame.Attr(frame.Import("os"), "devnull"), frame.String("w"));
        foreach (var name in new[] { "stdout", "stderr", "__stdout__", "__stderr__" }) Frame.Set(sys, name, log);
        var arguments = frame.Tuple([frame.String(Path.Combine(image, "desktop.py")), frame.String("run"),
            frame.String("--trust-code-sha256"), frame.String(Convert.ToHexStringLower(digest)),
            frame.String("--allow-dynamic"), frame.String("--capture-segments")]);
        Frame.Set(sys, "argv", frame.Invoke(builtins, "list", arguments));
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static nint RunApproved(nint self, nint args) => Dispatch(args, 0, desktop: true);

    private nint RunModule(Frame frame, nint args)
    {
        if (Frame.Count(args) != 3 || PyObject_IsTrue(frame.Item(args, 1)) != (_differentiating ? 1 : 0) ||
            PyObject_IsTrue(frame.Item(args, 2)) != 1)
            throw new NotSupportedException("The selected program needs unsupported training semantics.");
        var program = frame.Item(args, 0);
        _controls.Gradients(frame, _differentiating);
        // Keep the installed Ports adapter around the compiled module. Its named
        // outputs and detach of auxiliary (non-loss) views remain local to autograd.
        var ports = frame.Attr(program, "module");
        var inner = frame.Attr(ports, "inner");
        if (_saveState) _initialState = CaptureState(frame, inner);
        Frame.Set(ports, "inner", CompileModel(frame, inner));
        var arguments = frame.Attr(program, "arguments");
        using var files = _files.Enter(arguments);
        var values = InvokeModel(frame, ports, arguments);
        if (_differentiating)
        {
            var gradients = EvaluateGradients(frame, frame.Item(args, 1), arguments, values);
            if (!_backwardCompleted) throw new NotSupportedException("No gradient region was delegated.");
            if (_saveState && !CaptureState(frame, inner).AsSpan().SequenceEqual(_initialState))
                throw new NotSupportedException("This training program changes its own state.");
            values = frame.Own(PySequence_Concat(values, gradients));
        }
        return Frame.Retain(frame.Tuple([values, _observed]));
    }

    private void Record(Frame frame, nint module)
    {
        nint entry = frame.Own(PyDict_New());
        if (PyDict_SetItemString(entry, "nodes", frame.Call(_describe, module)) != 0 ||
            PyDict_SetItemString(entry, "reuse", frame.String("this-invocation-only")) != 0)
            throw Frame.Failed();
        frame.Invoke(_observed, "append", entry);
    }
}
