using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Runtime;

/// <summary>One ordered step of a PyTorch LSTM, including bias-free and projected variants.</summary>
internal static class RecurrentCell
{
    internal static void Lstm(ModelWeights weights, string prefix, int layer, Tensor input, Tensor hidden, Tensor cell,
        string suffix = "")
    {
        using var scope = NewDisposeScope();
        string end = $"_l{layer}{suffix}";
        var gates = weights.Linear(input, weights[prefix + "weight_ih" + end], weights.Optional(prefix + "bias_ih" + end));
        Advance(weights, prefix, end, gates, hidden, cell);
    }

    /// <summary>Advance hidden and cell in place. Input gates remain readable, including views into a batched projection.</summary>
    internal static void Advance(ModelWeights weights, string prefix, string end, Tensor inputGates, Tensor hidden, Tensor cell)
    {
        using var scope = NewDisposeScope();
        var recurrent = weights.Linear(hidden, weights[prefix + "weight_hh" + end], weights.Optional(prefix + "bias_hh" + end));
        var gates = recurrent.add_(inputGates).chunk(4, -1);
        cell.mul_(gates[1].sigmoid()).add_(gates[0].sigmoid() * gates[2].tanh());
        var output = gates[3].sigmoid() * cell.tanh();
        var projection = weights.Optional(prefix + "weight_hr" + end);
        hidden.copy_(projection is null ? output : weights.Linear(output, projection));
    }
}
