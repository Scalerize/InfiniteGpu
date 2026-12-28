using System.Runtime.InteropServices;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.Runtime.PyTorch;

namespace InfiniteGPU.PythonBridgeTests;

internal static class TwinHeadChecks
{
    internal static void Run(string runtime, string model, byte[] digest)
    {
        using var requests = Console.OpenStandardOutput();
        using var responses = Console.OpenStandardInput();
        using var session = new PyTorchSession(runtime, model, digest, new FxPipeExecutor(requests, responses), default);
        var x = Tensor([2, 3], [.2f, 1f, -1f, -1f, .5f, 2f]);
        var target = Tensor([2, 2], [.7f, .1f, -.2f, .5f]);
        var outputs = session.Invoke([x, target], ["loss", "prediction"]);
        if (outputs[0].Shape.Length != 0 || outputs[1].Shape is not [2, 2])
            throw new InvalidDataException("Unexpected output dimensions.");
        var prediction = MemoryMarshal.Cast<byte, float>(outputs[1].Data);
        ReadOnlySpan<float> linear = [-2.3f, .54f, -1f, .85f];
        var goals = MemoryMarshal.Cast<byte, float>(target.Data);
        float error = 0;
        for (int i = 0; i < linear.Length; ++i)
        {
            float value = MathF.Tanh(linear[i] + (i % 2 == 0 ? .15f : -.5f)) + .2f * linear[i];
            if (!(MathF.Abs(prediction[i] - value) < 1e-6f)) throw new InvalidDataException("Prediction mismatch.");
            error += (value - goals[i]) * (value - goals[i]);
        }
        if (!(MathF.Abs(error / 4 - BitConverter.ToSingle(outputs[0].Data)) < 1e-6f))
            throw new InvalidDataException("Loss mismatch.");
        Console.Error.WriteLine("PASS TwinHead. Internal transpose, tied weights, matmul, bias, tanh, FP32 literal and named outputs.");
    }

    private static FxTensor Tensor(int[] shape, ReadOnlySpan<float> data) =>
        new(FxElementType.Float32, shape, MemoryMarshal.AsBytes(data).ToArray());
}
