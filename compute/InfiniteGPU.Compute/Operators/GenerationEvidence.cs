namespace InfiniteGPU.Compute.Operators;

/// <summary>Bounded token generation. A graph may terminate early per row.
/// Padded decoder output is unambiguous only in conjunction with the returned lengths.</summary>
public sealed record GenerationEvidence(int Version, string Strategy, string Kind, int MaxNewTokens,
    int VocabSize, int PadTokenId, int[] EosTokenIds, int[] ForcedEosTokenIds,
    int? DecoderStartTokenId = null, int? ForcedBosTokenId = null,
    string? EncoderInput = null, string? TokenizerClass = null)
{
    internal void Validate(CaptureManifest manifest)
    {
        bool Id(int value) => (uint)value < (uint)VocabSize;
        bool Ids(int[] values) => values is { Length: <= 32 } && values.All(Id) &&
            values.Distinct().Count() == values.Length;
        bool task = Kind switch
        {
            "causal" => EncoderInput == null && manifest.Source.Task == "text-generation" && DecoderStartTokenId == null,
            "seq2seq" => DecoderStartTokenId is { } id && Id(id) && manifest.Source.Task == (EncoderInput switch
            {
                null => "text2text-generation",
                "pixel_values" => "image-to-text",
                "input_values" or "input_features" => "automatic-speech-recognition",
                _ => string.Empty
            }),
            _ => false
        };
        if (Version != 1 || Strategy != "greedy" || !task || MaxNewTokens is < 1 or > 128 ||
            VocabSize < 1 || !Id(PadTokenId) || !Ids(EosTokenIds) || !Ids(ForcedEosTokenIds) ||
            ForcedBosTokenId is { } bos && !Id(bos) ||
            manifest is not { Mode: "inference", Source.Kind: "transformers", Capture: { Processor: not null, Pipeline: null } } ||
            manifest.Outputs is not [
                { Name: "generated_ids", Dtype: "int64", Shape: [{ Symbol: "batch" }, { Size: { } limit }] },
                { Name: "generated_length", Dtype: "int64", Shape: [{ Symbol: "batch" }] }
            ] || limit != MaxNewTokens || !ValidInputs(manifest.Inputs))
            throw new InvalidDataException("A text generator requires a bounded greedy decoder, valid token IDs and output lengths.");
    }

    private bool ValidInputs(CapturePort[] inputs)
    {
        if (EncoderInput == null)
            return TokenizerClass == null &&
                inputs.Any(port => port.Name == "input_ids") &&
                inputs.Any(port => port.Name == "attention_mask") &&
                inputs.All(port => port.Name is "input_ids" or "attention_mask" or "token_type_ids" &&
                    port.Role == "input" && port.Dtype == "int64" &&
                    port.Shape is [{ Symbol: "batch" }, { Symbol: "sequence" }]);

        return EncoderInput is "pixel_values" or "input_features" or "input_values" &&
            TokenizerClass is { Length: > 0 and <= 128 } && char.IsAsciiLetter(TokenizerClass[0]) &&
            TokenizerClass.All(c => c == '_' || char.IsAsciiLetterOrDigit(c)) &&
            inputs.Any(port => port.Name == EncoderInput) &&
            inputs.All(port => port.Role == "input" && port.Shape is [{ Symbol: "batch" }, _, ..] &&
                port.Shape.Skip(1).All(axis => axis.Size > 0) &&
                (port.Name == EncoderInput ? port.Dtype == "float32" :
                    port.Name is "attention_mask" or "pixel_mask" && port.Dtype is "int64" or "int32" or "bool"));
    }
}
