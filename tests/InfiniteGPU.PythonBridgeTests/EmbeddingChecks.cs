using System.Runtime.InteropServices;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime.PyTorch;
using static InfiniteGPU.TestHost.DelegationFixture;

namespace InfiniteGPU.PythonBridgeTests;

/// <summary>Compose standard, already installed modules ahead of the immutable reviewed BRANCH fixture.</summary>
internal sealed class EmbeddingChecks(IFxExecutor runtime) : IFxExecutor
{
    private readonly HashSet<string> _calls = [];

    internal static void Run(string runtime, string model)
    {
        using var requests = Console.OpenStandardOutput();
        using var responses = Console.OpenStandardInput();
        var checks = new EmbeddingChecks(new FxPipeExecutor(requests, responses));
        using var session = new PyTorchSession(runtime, model, Convert.FromHexString(Digest), checks, default, Encoder);
        var indices = new FxTensor(FxElementType.Int64, [3], MemoryMarshal.AsBytes<long>(new long[] { 1, 0, 2 }).ToArray());
        var output = session.Invoke([indices]);
        if (output.Count != 2 || output[0].Shape is not [3, 2] || output[1].Shape.Length != 0 ||
            !checks._calls.IsSupersetOf(["embedding", "batch_norm", "relu_", "layer_norm", "silu"]))
            throw new InvalidDataException("A standard module failed to delegate its computation.");
        var scores = MemoryMarshal.Cast<byte, float>(output[0].Data);
        double mean = 0;
        for (int i = 0; i < scores.Length; ++i)
        {
            var (left, right) = (i / 2) switch { 0 => (1, 3), 1 => (0, 0), _ => (3, 1) };
            double a = .5 * (left - .5) / Math.Sqrt(1 + 1e-5) + .25;
            double b = 1.25 * (right + .5) / Math.Sqrt(4 + 1e-5) - .75;
            double delta = (Math.Max(0, a) - Math.Max(0, b)) / 2;
            double normalized = (i % 2 == 0 ? delta : -delta) / Math.Sqrt(delta * delta + .25);
            double expected = Math.Sin((i % 2 == 0 ? 2 : -.5) * normalized / (1 + Math.Exp(-normalized)));
            if (!(Math.Abs(scores[i] - expected) < 2e-5)) throw new InvalidDataException("Wrong embedded token value.");
            mean += expected / scores.Length;
        }
        if (!(Math.Abs(BitConverter.ToSingle(output[1].Data) - mean) < 2e-5))
            throw new InvalidDataException("Incorrect reduction after the branch.");
        Console.Error.WriteLine("PASS nn.Embedding(Int64), nn.BatchNorm1d, private nn.ReLU(inplace), nn.LayerNorm, nn.SiLU and BRANCH over three AppContainer callbacks.");
    }

    private static nint Encoder(Frame frame)
    {
        var torch = frame.Import("torch");
        CheckFunctionalArguments(frame, torch);
        var nn = frame.Attr(torch, "nn");
        var table = frame.Invoke(nn, "Embedding", frame.Integer(3), frame.Integer(2));
        var codec = new Tensors(frame, torch);
        var matrix = new FxTensor(FxElementType.Float32, [3, 2],
            MemoryMarshal.AsBytes<float>(new float[] { 0, 0, 1, 3, 3, 1 }).ToArray());
        frame.Invoke(frame.Attr(table, "weight"), "copy_", codec.Write(matrix));
        var batch = frame.Invoke(nn, "BatchNorm1d", frame.Integer(2));
        Pair("weight", .5f, 1.25f);
        Pair("bias", .25f, -.75f);
        Pair("running_mean", .5f, -.5f);
        Pair("running_var", 1, 4);
        var epsilon = frame.Invoke(frame.Import("builtins"), "float", frame.String("0.25"));
        return frame.Invoke(nn, "Sequential", table, batch, frame.Invoke(nn, "ReLU", frame.Boolean(true)),
            frame.Invoke(nn, "LayerNorm", frame.Integer(2), epsilon), frame.Invoke(nn, "SiLU"));

        void Pair(string parameter, float a, float b)
        {
            var pair = new FxTensor(FxElementType.Float32, [2], MemoryMarshal.AsBytes<float>(new[] { a, b }).ToArray());
            frame.Invoke(frame.Attr(batch, parameter), "copy_", codec.Write(pair));
        }
    }

    private static void CheckFunctionalArguments(Frame f, nint torch)
    {
        var builtins = f.Import("builtins");
        var dispatcher = new AtenDispatcher(f, torch, f.Attr(f.Attr(torch, "ops"), "aten"), builtins);
        var graph = f.Invoke(f.Attr(torch, "fx"), "Graph");
        var a = f.Invoke(graph, "placeholder", f.String("a"));
        var mask = f.Invoke(graph, "placeholder", f.String("mask"));
        var b = f.Invoke(graph, "placeholder", f.String("b"));
        var slots = new Dictionary<nint, int> { [a] = 0, [mask] = 1, [b] = 2 };
        var kwargs = f.Invoke(builtins, "dict");
        var method = dispatcher.Read(f, "call_method", f.String("where"), f.Tuple([a, mask, b]), kwargs, slots);
        var function = dispatcher.Read(f, "call_function", f.Attr(torch, "where"), f.Tuple([mask, a, b]), kwargs, slots);
        if (method.Call?.Slots is not [1, 0, 2] || function.Call?.Slots is not [1, 0, 2])
            throw new InvalidDataException("Tensor.where and torch.where must bind the same operands.");

        var functional = f.Attr(f.Attr(torch, "nn"), "functional");
        var none = f.Attr(builtins, "None");
        RejectUnsupported("embedding", f.Tuple([a, b, none, f.Integer(1)]));
        RejectUnsupported("embedding", f.Tuple([a, b, f.Integer(-1)]));
        RejectUnsupported("embedding", f.Tuple([a, b, none, none, f.Integer(2), f.Boolean(false), f.Boolean(true)]));
        RejectUnsupported("batch_norm", f.Tuple([a, b, b, a, a, f.Boolean(true)]));

        void RejectUnsupported(string name, nint arguments)
        {
            try { dispatcher.Read(f, "call_function", f.Attr(functional, name), arguments, kwargs, slots); }
            catch (NotSupportedException) { return; }
            throw new InvalidDataException($"An unsupported {name} invocation was accepted.");
        }
    }

    public IReadOnlyList<FxTensor> Execute(FxRegion region, IReadOnlyList<FxTensor> inputs, CancellationToken ct)
    {
        foreach (var step in region.Steps)
            if (step.Call != null) _calls.Add(step.Call.Name);
        return runtime.Execute(region, inputs, ct);
    }
}
