using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.Runtime.PyTorch;

namespace InfiniteGPU.PythonBridgeTests;

internal sealed class ProjectionChecks(IFxExecutor runtime) : IFxExecutor
{
    internal const string Digest = "8236b7615e46a7ebaded61aba0cb4941b2ebbba73d94d0f0ff328779f7870469";
    private float[]? _reference;

    internal static byte[] Source()
    {
        using var stream = typeof(ProjectionChecks).Assembly.GetManifestResourceStream("ProjectionFixture")!;
        using var reader = new StreamReader(stream);
        var source = Encoding.UTF8.GetBytes(reader.ReadToEnd().ReplaceLineEndings("\n"));
        if (!SHA256.HashData(source).AsSpan().SequenceEqual(Convert.FromHexString(Digest)))
            throw new InvalidDataException("Reviewed projection fixture changed.");
        return source;
    }

    internal static void Run(string runtime, string model)
    {
        using var requests = Console.OpenStandardOutput();
        using var responses = Console.OpenStandardInput();
        var checks = new ProjectionChecks(new FxPipeExecutor(requests, responses));
        using var session = new PyTorchSession(runtime, model, Convert.FromHexString(Digest), checks, default);
        var pixels = Enumerable.Range(0, 4 * 3 * 2 * 4).Select(i => (i % 11 - 5) / 8f).ToArray();
        var x = new FxTensor(FxElementType.Float32, [4, 3, 2, 4], MemoryMarshal.AsBytes<float>(pixels).ToArray());
        var output = session.Invoke([x]).Single();
        if (output.Shape is not [4, 5] || checks._reference == null) throw new InvalidDataException("Missing result.");
        var actual = Values(output);
        for (int i = 0; i < actual.Length; ++i)
            if (!(Math.Abs(actual[i] - checks._reference[i]) < 1e-6f))
                throw new InvalidDataException("Spatial projection mismatch.");
        Console.Error.WriteLine("PASS actual nn.Conv2d, two-axis means, nn.Linear and residual against independent C#.");
    }

    public IReadOnlyList<FxTensor> Execute(FxRegion region, IReadOnlyList<FxTensor> inputs, CancellationToken ct)
    {
        if (region.Steps.Count(s => s.Call?.Name == "conv2d") != 1 ||
            region.Steps.Count(s => s.Call is { Name: "mean", Overload: "dim" }) != 2)
            throw new InvalidDataException("Missing typed convolution or multi-axis mean.");
        var pixels = Values(inputs.Single(t => t.Shape is [4, 3, 2, 4]));
        var filters = Values(inputs.Single(t => t.Shape is [5, 3, 2, 4]));
        var weights = Values(inputs.Single(t => t.Shape is [5, 3]));
        var vectors = inputs.Where(t => t.Shape is [5]).ToArray();
        if (vectors.Length != 2 || !vectors.Any(t => !t.Data.AsSpan().ContainsAnyExcept((byte)0)))
            throw new InvalidDataException("Missing zero running mean.");
        var first = Values(vectors[0]);
        var second = Values(vectors[1]);
        _reference = new float[20];
        for (int row = 0; row < 4; ++row)
            for (int col = 0; col < 5; ++col)
            {
                double linear = first[col] + second[col];
                double convolution = 0;
                for (int j = 0; j < 24; ++j)
                {
                    var value = pixels[row * 24 + j];
                    convolution += (double)value * filters[col * 24 + j];
                    linear += (double)value * weights[col * 3 + j / 8] / 8;
                }
                _reference[row * 5 + col] = (float)(linear + Math.Tanh(convolution));
            }
        return runtime.Execute(region, inputs, ct);
    }

    private static ReadOnlySpan<float> Values(FxTensor t) => MemoryMarshal.Cast<byte, float>(t.Data);
}
