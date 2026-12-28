using System.Runtime.InteropServices;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.Runtime.PyTorch;

namespace InfiniteGPU.PythonBridgeTests;

internal sealed class LinearChecks(IFxExecutor runtime) : IFxExecutor
{
    private float[]? _expected;

    internal static void Run(string runtime, string model, byte[] digest)
    {
        using var requests = Console.OpenStandardOutput();
        using var responses = Console.OpenStandardInput();
        var executor = new LinearChecks(new FxPipeExecutor(requests, responses));
        using var session = new PyTorchSession(runtime, model, digest, executor, default);
        ReadOnlySpan<float> values = [.25f, 1, -1, -1, .5f, 2, 1, 0, 0, 0, .5f, -2];
        var input = new FxTensor(FxElementType.Float32, [4, 3], MemoryMarshal.AsBytes(values).ToArray());
        var output = session.Invoke([input]).Single();
        if (output.Shape is not [4, 2] || executor._expected == null)
            throw new InvalidDataException("Missing linear outputs.");
        var actual = Values(output);
        for (int i = 0; i < actual.Length; ++i)
            if (!(Math.Abs(actual[i] - executor._expected[i]) < 1e-6f))
                throw new InvalidDataException("Linear projection mismatch.");
        Console.Error.WriteLine("PASS nn.Linear. Weights, bias and Tanh compared with an independent C# projection.");
    }

    public IReadOnlyList<FxTensor> Execute(FxRegion region, IReadOnlyList<FxTensor> inputs, CancellationToken ct)
    {
        if (region.Steps is not [{ Op: FxOp.Transpose2D }, { Op: FxOp.MatMul }, { Op: FxOp.Add }, { Op: FxOp.Tanh }])
            throw new InvalidDataException("Unexpected linear decomposition.");
        var x = Values(inputs.Single(t => t.Shape is [4, 3]));
        var w = Values(inputs.Single(t => t.Shape is [2, 3]));
        var b = Values(inputs.Single(t => t.Shape is [2]));
        _expected = new float[8];
        for (int row = 0; row < 4; ++row)
            for (int col = 0; col < 2; ++col)
            {
                double sum = b[col];
                for (int k = 0; k < 3; ++k) sum += (double)x[3 * row + k] * w[3 * col + k];
                _expected[2 * row + col] = (float)Math.Tanh(sum);
            }
        return runtime.Execute(region, inputs, ct);
    }

    private static ReadOnlySpan<float> Values(FxTensor tensor) => MemoryMarshal.Cast<byte, float>(tensor.Data);
}
