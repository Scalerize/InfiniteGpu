using System.Text.Json;
using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Text;

internal sealed partial class HybridInference
{
    internal static MediaMarkers ReadMarkers(string directory)
    {
        string file = Path.Combine(directory, "tokenizer_config.json");
        using var config = File.Exists(file) ? Configuration.Read<JsonDocument>(directory, "tokenizer_config.json") : null;
        string path = Path.Combine(directory, "chat_template.jinja");
        using var template = File.Exists(path) ? File.OpenText(path) : null;
        return MediaMarkers.Read(config?.RootElement, template);
    }

    internal static int SpeechMarker(CheckpointTokenizer tokenizer, int token, string? configured)
    {
        string value = tokenizer.Decode([token], skipSpecial: false);
        if (string.IsNullOrEmpty(value) || configured != null && value != configured ||
            tokenizer.Ids(value) is not [var encoded] || encoded != token)
            throw new InvalidDataException("The speech start marker does not match the checkpoint tokenizer.");
        return token;
    }

    private Tensor Embed(CheckpointTokenizer tokenizer, MediaSequence media)
    {
        using var scope = NewDisposeScope();
        var markers = ReadMarkers(stage.Model);
        var layout = MediaLayout.ForHybrid(path, markers);
        string text = path.Speaking ? stage.Text("text") :
            layout.ResolveText(stage.Parameters.Inputs.TryGetValue("prompt", out var question) ? question.GetString() : null);
        var spans = media.Spans();
        int? speech = path.Speaking ? SpeechMarker(tokenizer, Model.SpeechStart!.Value, markers.AudioStartToken) : null;
        var ids = MediaPromptTokens.Encode(tokenizer, layout, text, Text.Vocabulary, spans, speech);
        var embedded = stage.Weights.Lookup(Text.Tokens[..^7], ids);
        for (int i = 0; i < spans.Length; i++)
            embedded.narrow(0, spans[i].Start, spans[i].Rows).copy_(media.Features[i]);
        return embedded.MoveToOuterDisposeScope();
    }
}
