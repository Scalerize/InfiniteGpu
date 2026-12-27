namespace InfiniteGPU.Contracts.Models;

/// <summary>Eligible terminal reductions for weighting shards by actual row count.
/// The forward graph still has to preserve independent, equal-width rows.</summary>
public static class TrainingMeanLoss
{
    public static bool Accepts(string domain, string operation, int inputs,
        IEnumerable<(string Name, long Integer, ReadOnlyMemory<byte> Text)> attributes) =>
        domain is "" or "ai.onnx" && operation switch
        {
            "ReduceMean" => inputs == 1 && !attributes.Any(a =>
                a.Name == "axes" || a.Name == "noop_with_empty_axes" && a.Integer != 0),
            "SoftmaxCrossEntropyLoss" => inputs == 2 && attributes.All(a =>
                a.Name != "ignore_index" && (a.Name != "reduction" || a.Text.Span.SequenceEqual("mean"u8))),
            _ => false
        };
}
