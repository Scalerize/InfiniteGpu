using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime.PyTorch;
using InfiniteGPU.TestHost;

namespace InfiniteGPU.PythonBridgeTests;

internal static class AutogradOracle
{
    private static LibrarySchema Schema(string name, string overload = "") =>
        AtenOperations.Resolve(name, overload) ?? throw Invalid();

    private static FxTensor Input() =>
        new(FxElementType.Float32, [2], MemoryMarshal.AsBytes(new float[] { 2, 3 }.AsSpan()).ToArray());

    private static void Check(FxTensor? value, params float[] expected)
    {
        if (value is not { Type: FxElementType.Float32 } ||
            !MemoryMarshal.Cast<byte, float>(value.Data.AsSpan()).SequenceEqual(expected)) throw Invalid();
    }

    internal static void Contracts()
    {
        var proof = new SignatureEvidence();
        foreach (var (name, overload) in AtenOperations.AutogradSignatures)
        {
            var command = Schema(name, overload);
            proof.Verify(command, () =>
            {
                var action = AtenOperations.GradientKind(command) ?? throw Invalid();
                var engine = new FxRegionExecutor(proof.For(command), default, 16384, training: true);
                bool list = action == GradientAction.AccumulateList;
                List<FxStep> steps = [new(FxOp.Square, 0), new(FxOp.Sum, 1)];
                if (list) steps.Add(new(FxOp.Sum, 0));
                var source = new FxRegion(41, 1, steps, list ? [2, 3] : [2]);
                var leaf = Input();
                var context = new FxGradientContext(915, source, [leaf], engine);
                if (!ReferenceEquals(leaf, context.RequiresGradient(Schema("requires_grad_"), 0))) throw Invalid();
                var results = context.Forward();
                Check(results[0], 13);
                if (list) Check(results[1], 5);
                Array.Fill(leaf.Data, (byte)0);
                if (action == GradientAction.Retain) context.RetainGradient(command, 1);

                if (action == GradientAction.Differentiate)
                {
                    var requested = context.Reverse(command, [0]);
                    Check(requested.Single(), 4, 6);
                    if (context.Gradient(0) != null) throw Invalid();
                }
                else
                {
                    LibrarySchema reverse = action is GradientAction.Accumulate or GradientAction.AccumulateInputs or
                        GradientAction.AccumulateList ? command : Schema("backward");
                    int[]? inputs = action == GradientAction.AccumulateInputs ? [0] : null;
                    FxTensor?[]? seeds = list ? [null, new(FxElementType.Float32, [], BitConverter.GetBytes(2f))] : null;
                    if (context.Reverse(reverse, inputs, seeds, true).Count != 0) throw Invalid();
                    if (list) Check(context.Gradient(0), 6, 8);
                    else Check(context.Gradient(0), 4, 6);
                    if (action == GradientAction.Retain) Check(context.Gradient(1), 1, 1);
                    context.Reverse(reverse, inputs, seeds);
                    if (list) Check(context.Gradient(0), 12, 16);
                    else Check(context.Gradient(0), 8, 12);
                    if (action == GradientAction.Retain) Check(context.Gradient(1), 2, 2);
                    if (action == GradientAction.ReadContext)
                    {
                        var dictionary = context.GetGradients(command, 915);
                        Check(dictionary[leaf], 8, 12);
                        Array.Clear(dictionary[leaf].Data);
                        Check(context.Gradient(0), 8, 12);
                        Reject(() => context.GetGradients(command, 916));
                    }
                }
                Reject(() => context.Reverse(Schema("backward")));
            });
        }
        proof.Complete(nameof(AutogradOracle));

        static void Reject(Action call)
        {
            try { call(); }
            catch (NotSupportedException) { return; }
            throw Invalid();
        }
    }

    internal static void Compare(nint torch, List<string> failures)
    {
        using var lifetime = new Frame();
        var before = lifetime.Invoke(torch, "is_grad_enabled");
        try
        {
            lifetime.Invoke(torch, "set_grad_enabled", lifetime.Boolean(true));
            foreach (var (name, overload) in AtenOperations.AutogradSignatures)
            {
                try
                {
                    using var f = new Frame();
                    var codec = new Tensors(f, torch);
                    nint x = codec.Write(Input());
                    if (f.Invoke(x, "requires_grad_", f.Boolean(true)) != x) throw Invalid();
                    nint y = f.Invoke(torch, "square", x);
                    f.Invoke(y, "retain_grad");
                    nint loss = f.Invoke(torch, "sum", y);
                    var auto = f.Attr(torch, "autograd");
                    int budget = 1 << 20;
                    if (name == "grad")
                    {
                        var calculated = f.Invoke(auto, "grad", f.Tuple([loss]), f.Tuple([x]));
                        Check(codec.Read(f.Item(calculated, 0), ref budget), 4, 6);
                        continue;
                    }
                    if (overload == "TensorList")
                    {
                        nint other = f.Invoke(torch, "sum", x);
                        f.Invoke(auto, "backward", f.Tuple([loss, other]),
                            f.Tuple([f.Invoke(torch, "ones_like", loss), f.Invoke(torch, "full_like", other, f.Integer(2))]));
                        Check(codec.Read(f.Attr(x, "grad"), ref budget), 6, 8);
                        continue;
                    }
                    if (name == "_backward")
                        f.CallNamed(f.Attr(auto, "backward"), loss, ("inputs", f.Tuple([x])));
                    else f.Invoke(loss, "backward");
                    Check(codec.Read(f.Attr(x, "grad"), ref budget), 4, 6);
                    if (name == "retain_grad") Check(codec.Read(f.Attr(y, "grad"), ref budget), 1, 1);
                }
                catch (Exception error) when (SignatureEvidence.MayContinue(error))
                {
                    failures.Add($"{name}.{overload} gradients ({error.GetType().Name})");
                }
            }
        }
        finally { lifetime.Invoke(torch, "set_grad_enabled", before); }
    }

    private static InvalidDataException Invalid() => new("Unexpected gradient or context state.");
}
