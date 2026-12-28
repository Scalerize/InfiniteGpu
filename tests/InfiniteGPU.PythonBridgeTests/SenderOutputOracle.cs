using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.TestHost;

namespace InfiniteGPU.PythonBridgeTests;

internal static class SenderOutputOracle
{
    private const string Sample = "synthetic output";

    internal static void Contracts()
    {
        var proof = new SignatureEvidence();
        foreach (var (name, overload) in AtenOperations.DiagnosticSignatures)
        {
            var schema = AtenOperations.Resolve(name, overload) ?? throw Invalid();
            proof.Verify(schema, () =>
            {
                bool warning = (AtenOperations.DiagnosticKind(schema) ?? throw Invalid()) == "Warn";
                if (AtenOperations.DiagnosticKind(schema with { }) != null) throw Invalid();
                var command = new SenderDiagnostic(Sample, warning);
                using var standard = new StringWriter();
                using var warnings = new StringWriter();
                for (int i = 0; i < 2; ++i) command.Emit(standard, warnings);
                var line = Sample + Environment.NewLine;
                if (standard.ToString() != (warning ? "" : line + line) ||
                    warnings.ToString() != (warning ? line : "") ||
                    command.ToString()!.Contains(Sample, StringComparison.Ordinal)) throw Invalid();
                proof.SenderOutput(schema, warning ? 1 : 2);
            });
        }
        proof.Complete(nameof(SenderOutputOracle));
    }

    internal static void Compare(nint torch, nint aten, FxCompiler compiler)
    {
        using var f = new Frame();
        nint text = f.String(Sample);
        var builtins = f.Import("builtins");
        var graph = f.Invoke(f.Attr(torch, "fx"), "Graph");
        var x = f.Invoke(graph, "placeholder", f.String("x"));
        nint Target(string name)
        {
            var packet = f.Attr(aten, name);
            return Frame.Int64(f.Invoke(builtins, "hasattr", packet, f.String("default"))) != 0
                ? f.Attr(packet, "default") : packet;
        }
        var print = Target("_print");
        var warn = Target("warn");
        f.Invoke(graph, "call_function", print, f.Tuple([text]));
        f.Invoke(graph, "call_function", warn, f.Tuple([text, f.Integer(2)]));
        var result = f.Invoke(graph, "call_function", f.Attr(torch, "mul"), f.Tuple([x, f.Integer(2)]));
        f.Invoke(graph, "output", result);
        var module = f.Invoke(f.Import("types"), "SimpleNamespace");
        Frame.Set(module, "graph", graph);
        var plan = compiler.Read(f, 0, module);
        if (plan.Prefix?.Length != 2 || plan.Region.Steps.Count != 1) throw Invalid();
        using var standard = new StringWriter { NewLine = "\n" };
        using var warnings = new StringWriter { NewLine = "\n" };
        plan.EmitPrefix(standard, warnings);
        plan.EmitPrefix(standard, warnings);

        // C++ _print would write into the binary IPC pipe. Compare the line and
        // once-per-node behavior against captured Python streams, never stdout.
        var stream = f.Invoke(f.Import("io"), "StringIO");
        for (int i = 0; i < 2; ++i) f.CallNamed(f.Attr(builtins, "print"), text, ("file", stream));
        if (standard.ToString() != Frame.Name(f.Invoke(stream, "getvalue"))) throw Invalid();
        var api = f.Import("warnings");
        var capture = f.Own(Api.PyDict_New());
        if (Api.PyDict_SetItemString(capture, "record", f.Boolean(true)) != 0) throw Frame.Failed();
        var scope = f.Own(Api.PyObject_Call(f.Attr(api, "catch_warnings"), f.Tuple([]), capture));
        var records = f.Invoke(scope, "__enter__");
        var none = f.Attr(builtins, "None");
        try
        {
            f.Invoke(api, "simplefilter", f.String("once"));
            f.Invoke(api, "warn", text);
            f.Invoke(api, "warn", text);
            if (Frame.Count(records) != 1 || warnings.ToString() !=
                Frame.Name(f.Invoke(builtins, "str", f.Attr(f.Item(records, 0), "message"))) + "\n") throw Invalid();
        }
        finally { f.Invoke(scope, "__exit__", none, none, none); }

        try
        {
            compiler.Scalars.ReadDiagnostic(f, print, f.Tuple([x]), f.Own(Api.PyDict_New()));
            throw Invalid();
        }
        catch (NotSupportedException) { }
        Console.Error.WriteLine("PASS sender output, captured Python line and warning, two cached executions.");
    }

    private static InvalidDataException Invalid() => new("Unexpected sender diagnostic behavior.");
}
