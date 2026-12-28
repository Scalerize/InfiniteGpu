using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge.CPython;
using static InfiniteGPU.PythonBridge.CPython.Api;

namespace InfiniteGPU.PythonBridge;

/// <summary>One local statement. Deliberately excludes its contents from ToString, traces and wire types.</summary>
internal sealed class SenderDiagnostic
{
    private readonly string _message;
    private readonly bool _warning;
    private int _emitted;

    internal SenderDiagnostic(string message, bool warning)
    {
        if (message.Length > 4096) throw new NotSupportedException("Diagnostic exceeds its limit.");
        _message = message;
        _warning = warning;
    }

    internal void Emit(TextWriter standard, TextWriter warnings)
    {
        if (!_warning) standard.WriteLine(_message);
        // TorchScript warns at most once per compiled node.
        else if (Interlocked.Exchange(ref _emitted, 1) == 0) warnings.WriteLine(_message);
    }
}

internal sealed partial class ScalarDispatcher
{
    private readonly Dictionary<nint, string> _diagnosticTargets = [];

    private void RegisterDiagnostics(Frame f, nint aten, nint builtins, nint exists)
    {
        foreach (var (name, overload) in AtenOperations.DiagnosticSignatures)
        {
            var schema = AtenOperations.Resolve(name, overload) ?? throw Invalid();
            var diagnostic = AtenOperations.DiagnosticKind(schema) ?? throw Invalid();
            if (Frame.Int64(f.Call(exists, aten, f.String(name))) == 0) continue;
            var packet = f.Attr(aten, name);
            _diagnosticTargets.Add(packet, diagnostic);
            if (Frame.Int64(f.Call(exists, packet, f.String("default"))) != 0)
                _diagnosticTargets.Add(f.Attr(packet, "default"), diagnostic);
        }
    }

    internal SenderDiagnostic? ReadDiagnostic(Frame f, nint target, nint args, nint kwargs)
    {
        if (!_diagnosticTargets.TryGetValue(target, out var command)) return null;
        int n = Frame.Count(args);
        bool warning = command == "Warn";
        if (n is < 1 or > 2 || !warning && n != 1) throw Invalid();
        var text = f.Item(args, 0);
        if (f.Type(text) != _text) throw Invalid();
        var level = n == 2 ? f.Item(args, 1) : warning ? PyDict_GetItemString(kwargs, "stacklevel") : 0;
        // Only the default warning site is available in this interpreter.
        if (Frame.Count(kwargs) != (n == 1 && level != 0 ? 1 : 0) ||
            level != 0 && (f.Type(level) != _integer || Frame.Int64(level) != 2)) throw Invalid();
        return new(Frame.Text(text, 4096), warning);
    }
}
