using System.Text.Json.Serialization;

namespace InfiniteGPU.Compute.Models;

public sealed partial record FlowConfiguration(int NumLatent, int DimLatent, int DimCondition, int ConditionTokens,
    int HiddenSize, int NumHeads, int NumSharedBlocks, int PatchSize, int TimeStartTokens, int TimeEndTokens,
    int TimeDeltaTokens, double LatentMean, double LatentStd, double TimeEpsilon, bool UseEma)
{
    public int Expansion { get; init; } = checked(HiddenSize * 2);
    [JsonIgnore] public string Prefix => UseEma ? "velocity_estimator_ema.module." : "velocity_estimator.";
    [JsonIgnore] public int BlockCount => checked(NumSharedBlocks + 2);
    [JsonIgnore] public int Patches => NumLatent / PatchSize;
    [JsonIgnore] public int TimeTokens => checked(TimeStartTokens + TimeEndTokens + TimeDeltaTokens);
    [JsonIgnore] public int Tokens => checked(Patches + ConditionTokens + TimeTokens);

    public void Validate()
    {
        if (NumLatent < 1 || DimLatent < 1 || DimCondition < 1 || ConditionTokens < 1 || HiddenSize < 1 ||
            Expansion < 1 || NumHeads < 1 || HiddenSize % NumHeads != 0 || NumSharedBlocks < 1 ||
            PatchSize < 1 || NumLatent % PatchSize != 0 || TimeStartTokens < 0 || TimeEndTokens < 0 ||
            TimeDeltaTokens < 0 || !double.IsFinite(LatentMean) || !double.IsFinite(LatentStd) || LatentStd <= 0 ||
            !double.IsFinite(TimeEpsilon) || TimeEpsilon is < 0 or >= 1)
            throw new InvalidDataException("Invalid mean-flow parameters.");
        _ = BlockCount;
        _ = Tokens;
        _ = checked(DimLatent * PatchSize);
    }
}
