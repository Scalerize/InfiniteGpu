namespace InfiniteGPU.Contracts.Models;

/// <summary>Names reserved by the derivative exporter. A graph with these private inputs
/// may initialize the optimizer, but cannot take user data or run an independent TrainStep.</summary>
public static class FrozenWeightPorts
{
    public const string Prefix = "ig_frozen_";
    public const string SourceKey = "infinitegpu.training.sourceSha256";
    public const string RevisionKey = "infinitegpu.training.revision";
    public const string TrainableKey = "infinitegpu.training.trainableSha256";
    public const int MaxInputs = 65536;

    public static bool IsPrivate(string name) =>
        name.Length == Prefix.Length + 5 && name.StartsWith(Prefix, StringComparison.Ordinal) &&
        !name.AsSpan(Prefix.Length).ContainsAnyExceptInRange('0', '9');
}
