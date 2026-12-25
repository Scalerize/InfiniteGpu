using InfiniteGPU.Compute.Speech;
using InfiniteGPU.Pipelines.Runtime;
using InfiniteGPU.Pipelines.Text;

namespace InfiniteGPU.Pipelines.Speech;

/// <summary>Bind the checkpoint's control-token roles once, on the decoder worker.
/// A null language slot asks the decoder to choose among the declared language tokens.</summary>
internal sealed record SpeechGeneration(GenerationSettings Settings, IReadOnlyList<int?> Prefix)
{
    internal static SpeechGeneration Read(StageContext stage, SequenceConfiguration config)
    {
        var settings = Configuration.Read<GenerationSettings>(stage.Model);
        if (File.Exists(Path.Combine(stage.Model, "generation_config.json")))
        {
            var generation = Configuration.Read<GenerationSettings>(stage.Model, "generation_config.json");
            // Newer checkpoints omit legacy forced_decoder_ids and declare the available roles instead.
            // Never revive an older forced language from config.json in this case.
            settings = generation.WithRolesFrom(settings);
        }
        string? language = stage.Parameters.Inputs.ContainsKey("language") ? stage.Text("language") : null;
        return Resolve(config, settings, language);
    }

    internal static SpeechGeneration Resolve(SequenceConfiguration config, GenerationSettings settings, string? language)
    {
        int vocabulary = config.SpeechEncoder is { Vocabulary: > 0 } speech ? speech.Vocabulary : config.VocabSize;
        var languages = SpeechLanguages.Tokens(settings.Languages, vocabulary);
        var prefix = settings.SpeechPrefix(config.DecoderStartTokenId, vocabulary, config.Capacity, language);
        return new(settings with { Languages = languages }, prefix);
    }
}
