using System.Runtime.InteropServices;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime.PyTorch;

namespace InfiniteGPU.PythonBridgeTests;

internal sealed class RoutedChecks : IFxExecutor
{
    private readonly List<FxRegion> _invocations = [];
    private bool _flip;
    private bool _corrupt;
    private IFxExecutor? _runtime;

    internal static void Run(string runtime, string model, byte[] digest)
    {
        var executor = new RoutedChecks();
        using var lifetime = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        Expect<InvalidDataException>(() => new PyTorchSession(runtime, model, new byte[32], executor, lifetime.Token));
        using var session = new PyTorchSession(runtime, model, digest, executor, lifetime.Token);
        Task.Run(() => Expect<InvalidOperationException>(() => session.Invoke([]))).GetAwaiter().GetResult();
        var first = Floats([2, 2], [.2f, 1.4f, .3f, -.1f]);
        Verify(first, positive: true);
        int compiled = session.CompilationCount;
        Verify(first, positive: true);
        if (compiled < 2 || session.CompilationCount != compiled)
            throw new InvalidDataException("Expected Dynamo graph reuse.");
        Verify(Floats([2, 2], [-.2f, -1.4f, -.3f, .1f]), positive: false);
        Verify(Floats([3, 2], [.2f, 1.4f, .3f, -.1f, 2f, -.8f]), positive: true);
        // A test-only altered scalar proves the Python branch uses the response,
        // even if the original input would have chosen the opposite branch.
        executor._flip = true;
        Verify(first, positive: false);
        executor._flip = false;
        using var requests = Console.OpenStandardOutput();
        using var responses = Console.OpenStandardInput();
        executor._runtime = new FxPipeExecutor(requests, responses);
        Verify(first, positive: true);
        Verify(Floats([2, 2], [-.2f, -1.4f, -.3f, .1f]), positive: false);
        executor._corrupt = true;
        Expect<InvalidDataException>(() => session.Invoke([first]));
        Console.Error.WriteLine($"PASS Routed in AppContainer. {session.CompilationCount} compilations and " +
            $"{executor._invocations.Count} region calls including four across the ORT broker pipe. " +
            "Both branches, reuse, resize, overridden gate and rejected payload.");

        void Verify(FxTensor x, bool positive)
        {
            int start = executor._invocations.Count;
            var outputs = session.Invoke([x]);
            if (outputs.Count != 2 || !outputs[0].Shape.AsSpan().SequenceEqual(x.Shape) ||
                outputs[1].Shape.Length != 0 || executor._invocations.Count != start + 2 ||
                executor._invocations[start].Steps[^1].Op != FxOp.Greater ||
                !executor._invocations[start + 1].Steps.Any(s => s.Op == (positive ? FxOp.Sin : FxOp.Square)))
                throw new InvalidDataException("The branch was not delegated.");
            Compare(outputs, x, positive);
        }
    }

    internal static void RunEager(string runtime, string model, byte[] digest)
    {
        using var requests = Console.OpenStandardOutput();
        using var responses = Console.OpenStandardInput();
        var executor = new RoutedChecks { _runtime = new FxPipeExecutor(requests, responses) };
        using var session = new PyTorchSession(runtime, model, digest, executor, default);
        using var frame = new Frame();
        var torch = frame.Import("torch");
        // Exercise the real uncompiled dispatch path without adding model code.
        frame.Invoke(frame.Attr(torch, "compiler"), "set_stance", frame.String("force_eager"));
        var positive = Floats([2, 2], [.2f, 1.4f, .3f, -.1f]);
        Check(positive, true);
        Check(Floats([2, 2], [-.2f, -1.4f, -.3f, .1f]), false);

        var routed = frame.Attr(frame.Import("approved_model"), "Routed");
        var mutation = frame.Invoke(frame.Attr(torch, "nn"), "ReLU", frame.Boolean(true));
        Frame.Set(routed, "forward", frame.Attr(mutation, "forward"));
        Expect<NotSupportedException>(() => session.Invoke([positive]));
        if (executor._invocations.Count != 10)
            throw new InvalidDataException("A mutation reached the broker.");
        Console.Error.WriteLine("PASS both uncompiled branches, 10 delegated ATen calls, scalar control and rejected mutation.");

        void Check(FxTensor x, bool expected)
        {
            int start = executor._invocations.Count;
            var outputs = session.Invoke([x]);
            var calls = executor._invocations.Skip(start).ToArray();
            if (session.CompilationCount != 0 || calls.Length != 5 || calls.Any(c => c.Steps.Count != 1) ||
                calls[0].Steps.Single().Op != FxOp.Sum || calls[1].Steps.Single().Op != FxOp.Greater ||
                calls[2].Steps.Single().Op != FxOp.Multiply || calls[4].Steps.Single().Op != FxOp.Mean)
                throw new InvalidDataException("Missing eager ATen calls.");
            Compare(outputs, x, expected);
        }
    }

    private static void Compare(IReadOnlyList<FxTensor> outputs, FxTensor x, bool positive)
    {
        if (outputs.Count != 2 || !outputs[0].Shape.AsSpan().SequenceEqual(x.Shape) ||
            outputs[1].Shape.Length != 0) throw new InvalidDataException("Unexpected routed output.");
        var values = Values(x);
        float sum = 0;
        for (int i = 0; i < values.Length; i++)
        {
            var input = values[i] * (i % 2 == 0 ? 2f : -.5f);
            var expected = positive ? (float)Math.Sin(input) : input * input;
            sum += expected;
            Equal(expected, Values(outputs[0])[i]);
        }
        Equal(sum / values.Length, Values(outputs[1])[0]);
    }

    public IReadOnlyList<FxTensor> Execute(FxRegion region, IReadOnlyList<FxTensor> inputs, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        _invocations.Add(region);
        if (_corrupt) return [new FxTensor(FxElementType.Bool, [], [2])];
        if (_runtime != null) return _runtime.Execute(region, inputs, ct);
        var slots = inputs.ToList();
        foreach (var step in region.Steps)
        {
            var left = slots[step.Input];
            var values = Values(left).ToArray();
            slots.Add(step.Op switch
            {
                FxOp.Sum => Floats([], [values.Sum()]),
                FxOp.Greater => new(FxElementType.Bool, [], [((values.Single() > step.Scalar!.Value) ^ _flip) ? (byte)1 : (byte)0]),
                FxOp.Multiply => Multiply(left, slots[step.Other!.Value]),
                FxOp.Sin => Floats(left.Shape, Array.ConvertAll(values, MathF.Sin)),
                FxOp.Square => Floats(left.Shape, Array.ConvertAll(values, x => x * x)),
                FxOp.Mean => Floats([], [values.Average()]),
                _ => throw new NotSupportedException()
            });
        }
        return region.Outputs.Select(i => slots[i]).ToArray();
    }

    private static FxTensor Multiply(FxTensor input, FxTensor scale)
    {
        if (input.Shape is not [_, 2] || scale.Shape is not [2]) throw new InvalidDataException();
        var result = Values(input).ToArray();
        var weights = Values(scale);
        for (int i = 0; i < result.Length; ++i) result[i] *= weights[i % 2];
        return Floats(input.Shape, result);
    }

    private static FxTensor Floats(int[] shape, ReadOnlySpan<float> data) =>
        new(FxElementType.Float32, shape, MemoryMarshal.AsBytes(data).ToArray());

    private static ReadOnlySpan<float> Values(FxTensor tensor) =>
        tensor.Type == FxElementType.Float32 ? MemoryMarshal.Cast<byte, float>(tensor.Data) : throw new InvalidDataException();

    private static void Equal(float expected, float actual)
    {
        if (!float.IsFinite(actual) || Math.Abs(expected - actual) > 1e-6f)
            throw new InvalidDataException("Incorrect delegated output.");
    }

    private static void Expect<T>(Action run) where T : Exception
    {
        try { run(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }
}
