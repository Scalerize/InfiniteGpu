using System.Runtime.InteropServices;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using InfiniteGPU.Runtime.PyTorch;

namespace InfiniteGPU.PythonBridgeTests;

internal static class ContractChecks
{
    internal static void Run()
    {
        FxOp[] first = [FxOp.Sum, FxOp.Greater, FxOp.Multiply, FxOp.Sin, FxOp.Square, FxOp.Mean];
        for (int i = 0; i < first.Length; ++i)
            if ((int)first[i] != i) throw new InvalidDataException("A version 1 opcode changed.");
        PlanChecks.Run();
        var executor = new FxRegionExecutor(new RegionRuntime([OrtRegionBackend.Cpu(1)]), default, 1024, training: true);
        OpcodeChecks.Run(executor);
        FxTensor x = Floats([2, 2], [1, 2, 3, 4]);
        var step = new FxStep(FxOp.Add, 0, Scalar: .5f);
        var region = new FxRegion(2, 1, [step, new(FxOp.MeanAxis, 1, Scalar: -1)], [2]);
        var result = executor.Execute(region, [x], default).Single();
        if (result.Shape is not [2] || !Values(result).SequenceEqual([2f, 4f])) throw new InvalidDataException();
        foreach (var bad in new FxStep[]
        {
            step with { Op = (FxOp)9999 }, step with { Other = 0 }, step with { Scalar = float.NaN },
            step with { Input = 1 }, step with { Op = FxOp.Log }, step with { Op = FxOp.MatMul },
            step with { Op = FxOp.Softmax }, new(FxOp.Subtract, 0), new(FxOp.Square, 0, 0)
        }) Reject<InvalidDataException>(() => bad.Validate(1));
        Reject<NotSupportedException>(() => executor.Execute(new(0, 1, [new(FxOp.Transpose2D, 0)], [1]), [x], default));
        Reject<NotSupportedException>(() => FxGradients.Forward(new(0, 1, [new(FxOp.Greater, 0, 0)], [1])));
        DerivativeChecks.Run(executor);
        Reject<InvalidDataException>(() => executor.Execute(new(0, 1, [new(FxOp.Softmax, 0, Scalar: 3)], [1]), [x], default));
        var scale = Floats([1, 2], [2, -1]);
        var model = new FxRegion(1, 2, [new(FxOp.Multiply, 0, 1), new(FxOp.Square, 2), new(FxOp.Mean, 3)], [4]);
        var forward = executor.Execute(FxGradients.Forward(model), [x, scale], default);
        var backward = FxGradients.Backward(model, [x, scale, .. forward], [Floats([], [1])]);
        if (backward.Inputs.Length != 5 || backward.Inputs.Contains(forward[1]) || backward.Inputs.Contains(forward[2]))
            throw new InvalidDataException("A backward request exposed unused square or loss values.");
        var derivatives = executor.Execute(backward.Region, backward.Inputs, default);
        if (!Values(derivatives[0]).SequenceEqual([2f, 1f, 6f, 2f]) ||
            derivatives[1].Shape is not [1, 2] || !Values(derivatives[1]).SequenceEqual([10f, -10f]))
            throw new InvalidDataException("Invalid broadcast derivatives.");
        Console.WriteLine("PASS FX contract. Stable v1 codes, scalar and axis, invalid overloads and escaped views, broadcast derivatives without unused activations.");
    }

    private static FxTensor Floats(int[] shape, ReadOnlySpan<float> data) =>
        new(FxElementType.Float32, shape, MemoryMarshal.AsBytes(data).ToArray());

    private static ReadOnlySpan<float> Values(FxTensor tensor) => MemoryMarshal.Cast<byte, float>(tensor.Data);

    private static void Reject<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }
}
