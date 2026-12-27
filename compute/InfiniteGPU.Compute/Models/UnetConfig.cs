using System.Text.Json;

namespace InfiniteGPU.Compute.Models;

/// <summary>One configuration for U-Net shape checks, partition sizing and execution.</summary>
public sealed record UnetConfig
{
    public required int[] BlockOutChannels { get; init; }
    public int InChannels { get; init; }
    public int OutChannels { get; init; }
    public int AdditionTimeEmbedDim { get; init; }
    public int NormNumGroups { get; init; } = 32;
    public double NormEps { get; init; } = 1e-5;
    public JsonElement AttentionHeadDim { get; init; }
    public JsonElement CrossAttentionDim { get; init; }
    public int PromptWidth => At(CrossAttentionDim, 0, 0);
    public JsonElement NumAttentionHeads { get; init; }
    public JsonElement LayersPerBlock { get; init; }
    public string[] DownBlockTypes { get; init; } = [];
    public string[] UpBlockTypes { get; init; } = [];
    public string ActFn { get; init; } = "silu";
    public double MidBlockScaleFactor { get; init; } = 1;
    public int? TimeCondProjDim { get; init; }
    public int ConditioningLayers { get; init; }
    public bool Temporal => DownBlockTypes.Any(block => block is "CrossAttnDownBlock3D" or "DownBlock3D");
    public bool FlipSinToCos { get; init; } = true;
    public bool CenterInputSample { get; init; }
    public int FreqShift { get; init; }
    public int DownsamplePadding { get; init; } = 1;
    private static int At(JsonElement item, int index, int fallback) => item.ValueKind switch
    {
        JsonValueKind.Array when index >= item.GetArrayLength() =>
            throw new InvalidDataException("A U-Net level has no corresponding setting."),
        JsonValueKind.Array => item[index].GetInt32(),
        JsonValueKind.Number => item.GetInt32(),
        _ => fallback
    };
    public int Layers(int index) => At(LayersPerBlock, index, 2);
    public int TemporalProjectionWidth => checked(8 * At(AttentionHeadDim, 0, 8));

    public int Heads(int index)
    {
        int value = At(NumAttentionHeads, index, At(AttentionHeadDim, index, 8));
        if (value <= 0 || BlockOutChannels[index] % value != 0)
            throw new InvalidDataException("Invalid U-Net attention dimensions.");
        // The 3D ABI uses attention_head_dim as a width, the original 2D one as a count.
        return Temporal ? BlockOutChannels[index] / value : value;
    }
}
