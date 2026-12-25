using System.Text.Json;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

public sealed partial class TensorSchema
{
    private SequenceTables BindSequenceTables(JsonElement config, TensorProgram program, PipelineNetwork network)
    {
        var classification = network.SequenceClassifier;
        string prefix = classification?.Prefix ?? config.GetProperty("sequence_positions").GetProperty("prefix").GetString()
            ?? throw new InvalidDataException(TensorProgram.Incomplete);
        bool relative = classification is { RelativeWidth: > 0 } || program.Implementation is "t5" or "mt5" or "umt5";
        bool individual = classification?.PerLayerBias ?? (relative && config.GetProperty("scalable_attention").GetBoolean());
        string? projection = !relative && Has("proj_out.weight") ? "proj_out.weight" :
            Has("lm_head.weight") ? "lm_head.weight" : null;
        return new(prefix, !Has(prefix + "encoder.embed_tokens.weight"), !Has(prefix + "decoder.embed_tokens.weight"),
            individual, relative, projection)
        {
            EncoderOnly = classification == null && !program.Supports("text2text-generation")
        };
    }
}
