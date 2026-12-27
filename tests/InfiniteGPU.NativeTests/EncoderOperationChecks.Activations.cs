using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Language.Numerics;
using static TorchSharp.torch;

internal static partial class EncoderOperationChecks
{
    private static void CheckActivationAliases()
    {
        using var scope = NewDisposeScope();
        var input = tensor(new[] { -3f, -0.5f, 0f, .125f, 2f });
        var used = new HashSet<PointwiseKind>();
        foreach (string[] aliases in new string[][]
        {
            ["gelu", "gelu_python"], ["gelu_new", "gelu_fast", "gelu_pytorch_tanh"], ["quick_gelu"],
            ["relu"], ["relu2"], ["silu", "swish"], ["tanh"], ["sigmoid"], ["mish"], ["linear", "identity"]
        })
        {
            var operation = PointwiseActivation.Parse(aliases[0]);
            var expected = Pointwise.Activate(input, aliases[0]).data<float>().ToArray();
            if (operation == PointwiseKind.Unknown || !used.Add(operation) || !expected.All(float.IsFinite))
                throw new InvalidDataException("A native activation has no corresponding checkpoint operation.");
            foreach (string name in aliases)
                if (PointwiseActivation.Parse(name) != operation ||
                    !Pointwise.Activate(input, name).data<float>().ToArray().SequenceEqual(expected))
                    throw new InvalidDataException("An activation alias changed the worker result.");
        }
        if (used.Count + 1 != Enum.GetValues<PointwiseKind>().Length || PointwiseActivation.Supports("unknown"))
            throw new InvalidDataException("Insufficient coverage of worker activations.");
        Console.WriteLine($"PASS {used.Count} native activation types and their aliases produce identical values.");
    }
}
