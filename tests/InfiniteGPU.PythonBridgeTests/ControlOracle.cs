using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime;
using InfiniteGPU.TestHost;
using static InfiniteGPU.PythonBridge.CPython.Api;

namespace InfiniteGPU.PythonBridgeTests;

internal static class ControlOracle
{
    internal static void Contracts()
    {
        var proof = new SignatureEvidence();
        foreach (var (name, overload) in AtenOperations.ControlSignatures)
        {
            var schema = AtenOperations.Resolve(name, overload)!;
            proof.Verify(schema, () =>
            {
                var operation = AtenOperations.ControlKind(schema) ?? throw Invalid();
                var before = new ControlState(ulong.MaxValue, 197, false);
                var request = operation switch
                {
                    ModelControl.CreateGenerator or ModelControl.ResetDefault or ModelControl.ResetGenerator =>
                        new ControlCall(operation, Seed: -2),
                    ModelControl.SetGradientMode => new ControlCall(operation, Enabled: true),
                    _ => new ControlCall(operation)
                };
                var actual = ModelControls.Apply(request, before);
                var expected = operation switch
                {
                    ModelControl.InitialSeed => before,
                    ModelControl.SetGradientMode => before with { Gradients = true },
                    ModelControl.NewSeed => new ControlState(actual.Seed, 0, false),
                    _ => new ControlState(ulong.MaxValue - 1, 0, false)
                };
                if (actual != expected) throw Invalid();
                if (operation == ModelControl.NewSeed)
                {
                    var reset = ModelControls.Apply(new(ModelControl.ResetGenerator, unchecked((long)actual.Seed)), before);
                    if (actual != reset) throw Invalid();
                }
                proof.Control(schema, request, actual);
            });
        }
        proof.Complete(nameof(ControlOracle));
    }

    internal static void Compare(nint torch, nint aten, List<string> failures)
    {
        using var lifetime = new Frame();
        var controls = new SessionControls(lifetime, torch, aten, lifetime.Import("builtins"));
        var global = lifetime.Attr(torch, "default_generator");
        var state = lifetime.Invoke(global, "get_state");
        var flag = lifetime.Invoke(torch, "is_grad_enabled");
        try
        {
            foreach (var (name, overload) in AtenOperations.ControlSignatures)
            {
                try
                {
                    using var f = new Frame();
                    var schema = AtenOperations.Resolve(name, overload)!;
                    nint gen = f.Invoke(torch, "Generator");
                    nint keywords = f.Own(PyDict_New());
                    nint target = gen;
                    nint[] args = [];
                    switch (AtenOperations.ControlKind(schema))
                    {
                        case ModelControl.CreateGenerator:
                            if (PyDict_SetItemString(keywords, "seed", f.Integer(-2)) != 0) throw Frame.Failed();
                            break;
                        case ModelControl.InitialSeed:
                            f.Invoke(gen, "manual_seed", f.Integer(-2));
                            f.CallNamed(f.Attr(torch, "rand"), f.Integer(3), ("generator", gen));
                            args = [gen];
                            break;
                        case ModelControl.ResetGenerator:
                            args = [gen, f.Integer(-2)];
                            break;
                        case ModelControl.ResetDefault:
                            target = global;
                            args = [f.Integer(-2)];
                            break;
                        case ModelControl.NewSeed:
                            args = [gen];
                            break;
                        case ModelControl.SetGradientMode:
                            args = [f.Boolean(Frame.Int64(flag) == 0)];
                            break;
                        default: throw Invalid();
                    }
                    var previous = f.Invoke(target, "get_state");
                    var result = controls.Execute(f, schema, f.Tuple(args), keywords);
                    if (name == "set_grad_enabled")
                    {
                        if (Frame.Int64(f.Invoke(torch, "is_grad_enabled")) == Frame.Int64(flag)) throw Invalid();
                        controls.Gradients(f, Frame.Int64(flag) == 1);
                        continue;
                    }
                    if (name == "Generator") target = result;
                    if (name == "initial_seed")
                    {
                        if (Frame.Int64(result) != -2 || Frame.Int64(f.Invoke(torch, "equal",
                            previous, f.Invoke(gen, "get_state"))) != 1) throw Invalid();
                        continue;
                    }
                    if (overload == "generator" && result != gen) throw Invalid();
                    var reference = f.Invoke(torch, "Generator");
                    f.Invoke(reference, "manual_seed", name == "seed" ? result : f.Integer(-2));
                    if (Frame.Int64(f.Invoke(torch, "equal", f.Invoke(reference, "get_state"),
                        f.Invoke(target, "get_state"))) != 1) throw Invalid();
                    var left = f.CallNamed(f.Attr(torch, "rand"), f.Integer(17), ("generator", reference));
                    var right = f.CallNamed(f.Attr(torch, "rand"), f.Integer(17), ("generator", target));
                    if (Frame.Int64(f.Invoke(torch, "equal", left, right)) != 1) throw Invalid();
                }
                catch (Exception error) when (SignatureEvidence.MayContinue(error))
                {
                    failures.Add($"{name}.{overload} control ({error.GetType().Name})");
                }
            }
        }
        finally
        {
            lifetime.Invoke(global, "set_state", state);
            lifetime.Invoke(torch, "set_grad_enabled", flag);
        }
    }

    private static InvalidDataException Invalid() => new("Unexpected model control result.");
}
