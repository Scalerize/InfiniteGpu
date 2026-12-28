using System.Collections.Frozen;
using System.Text.RegularExpressions;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Contracts.Models;
using static InfiniteGPU.Compute.Models.SentencePieceVocabulary;

namespace InfiniteGPU.Compute.Hub;

/// <summary>One set of data-only filename and revision rules for local planning and remote reads.</summary>
internal static partial class RepositoryFiles
{
    internal const string IndexSuffix = ".index.json";

    internal static bool GgufWeight(string file) => file.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase);

    internal static bool CaptureWeight(string file) =>
        file.EndsWith(".safetensors", StringComparison.Ordinal) || IsConverted(file) || GgufWeight(file) ||
        file.EndsWith(".bin", StringComparison.OrdinalIgnoreCase) || file.EndsWith(".pt", StringComparison.OrdinalIgnoreCase) ||
        file.EndsWith(".pth", StringComparison.OrdinalIgnoreCase) || file.EndsWith(".ckpt", StringComparison.OrdinalIgnoreCase);

    internal static bool IsProgramFile(string? path)
    {
        if (path is not { Length: > 0 and <= 384 } || !HubReference.Relative(path)) return false;
        if (GgufWeight(path))
            return !HubReference.IsNumberedWeight(path) || GgufVolumeName.IsFirst(Path.GetFileName(path));
        if (path.EndsWith(IndexSuffix, StringComparison.Ordinal))
            return !GgufWeight(path[..^IndexSuffix.Length]) && CaptureWeight(path[..^IndexSuffix.Length]);
        return CaptureWeight(path) && !HubReference.IsNumberedWeight(path);
    }

    // Staged files contain model data only. Convert tensor-only ZIP records to SafeTensors before execution.
    internal static readonly FrozenSet<string> Metadata = new[]
    {
        "config.json", "processor_config.json", "preprocessor_config.json", "image_processor_config.json",
        "feature_extractor_config.json", "video_preprocessor_config.json", "generation_config.json",
        "tokens.json", "tokenizer.json", "tokenizer_config.json", "special_tokens_map.json", "added_tokens.json",
        "vocab.txt", "vocab.json", "merges.txt", "tokenizer.model", "spiece.model", "sentencepiece.bpe.model",
        "chat_template.json", "chat_template.jinja", "model.safetensors.index.json", "pytorch_model.bin.index.json", "normalizer.json",
        "sentencepiece.model", "tokenizer.model.v3", "bpe.codes", "vocab.bpe",
        PairedSentencePiece.Source, PairedSentencePiece.Target, PairedSentencePiece.TargetVocabulary
    }.ToFrozenSet(StringComparer.Ordinal);

    [GeneratedRegex(@"\A(?:model(?:-\d{5}-of-\d{5})?\.safetensors|pytorch_model(?:-\d{5}-of-\d{5})?\.bin)\z", RegexOptions.CultureInvariant)]
    internal static partial Regex WeightFile();

    internal static bool CompatibilityMetadata(string name) =>
        name is "tokenizer.json" or "tokenizer_config.json" or "special_tokens_map.json" or
            "added_tokens.json" or "chat_template.jinja" or "chat_template.json" or "normalizer.json";

    internal static bool PieceMetadata(string file) =>
        file is Config or Special or Added || Names.Contains(file);

    [GeneratedRegex(@"\A(?:model|diffusion_pytorch_model|pytorch_model)(?:\.fp16)?(?:-\d{5}-of-\d{5})?\.(?:safetensors|bin|gguf)\z", RegexOptions.CultureInvariant)]
    internal static partial Regex ComponentWeight();

    internal static bool IsComponent(string folder) =>
        folder is "text_encoder" or "text_encoder_2" or "image_encoder" or "unet" or "transformer" or "transformer_2" or "vae";

    internal static bool IsVocabularyFile(string name) =>
        name is "tokenizer.json" or "vocab.txt" or "vocab.json" or "merges.txt" || PieceMetadata(name);

    internal static string? LocalComponentName(string remote)
    {
        if (remote == "model_index.json") return remote;
        if (remote == "scheduler/scheduler_config.json") return "scheduler_config.json";
        if (remote == "tokenizer_2/tokenizer.json") return "tokenizer_2.json";
        if (remote == LocalVocabulary.ByteConfigurationSource) return LocalVocabulary.ByteConfiguration;
        if (remote == "feature_extractor/preprocessor_config.json") return "preprocessor_config.json";
        int slash = remote.IndexOf('/');
        if (slash < 1) return null;
        string folder = remote[..slash], name = remote[(slash + 1)..];
        if (folder == "tokenizer" && Metadata.Contains(name) && name != "config.json") return name;
        if (!IsComponent(folder) || name != "config.json" && !ComponentWeight().IsMatch(name)) return null;
        return folder + "." + name;
    }

    internal static bool IsAllowed(PipelineFile file)
    {
        if (file.Bytes < 1) return false;
        if (file.IsDescription)
            return file.Name == file.Remote && file.Content != null && file.Content.Length == file.Bytes &&
                file.Bytes <= ComponentCheckpoint.MaxDescriptionBytes && file.Digest is { Length: 64 } &&
                file.Component == null && file.Checkpoint == null && file.CheckpointHeader == null;
        if (file.Component is { } origin && (!HubRevision.ValidName(origin.Repository) ||
            !HubRevision.ValidCommit(origin.Revision) || origin.File != file.Remote || !HubReference.Relative(origin.File)))
            return false;
        if (file.Checkpoint is { } component)
            return file.TensorPrefix == null && !file.Embedded && file.Content == null &&
                HubReference.Relative(file.Remote) && component.IsValid(file) &&
                ComponentWeight().IsMatch(file.Name.AsSpan(file.Name.IndexOf('.') + 1));
        if (file.Name == LocalVocabulary.ByteConfiguration)
            return file.Remote == LocalVocabulary.ByteConfigurationSource &&
                file.Bytes <= LocalVocabulary.ByteConfigurationLimit && file.Content == null && file.CheckpointHeader == null;
        if (file.ComponentVocabulary)
            return HubReference.Relative(file.Remote) && file.Content == null && file.CheckpointHeader == null &&
                ((file.Remote == file.Name || file.Remote.EndsWith("/" + file.Name, StringComparison.Ordinal)) &&
                    IsVocabularyFile(file.Name) ||
                LocalVocabulary.Additional(file.Name) && file.Component != null &&
                    (file.Remote == "tokenizer.json" || file.Remote.EndsWith("/tokenizer.json", StringComparison.Ordinal)));
        if (IsGguf(file)) return file.Component == null && file.CheckpointHeader == null &&
            file.Name == GgufSource.Name(GgufVolumeName.Parse(file.Remote).Part);
        if (file.CheckpointHeader != null && !file.Name.EndsWith(".bin", StringComparison.Ordinal) &&
            !IsConverted(file.Name)) return false;
        if (IsConverted(file.Name))
            return file.Component == null && HubReference.Relative(file.Remote) && (Flax.Matches(file) || Keras.Matches(file));
        if (file.Component is { } source)
            return file.Remote == source.File && HubRevision.ValidName(source.Repository) &&
                HubRevision.ValidCommit(source.Revision) && HubReference.Relative(source.File) &&
                source.File.EndsWith(".safetensors", StringComparison.Ordinal) && WeightFile().IsMatch(file.Name);
        if (file.Name == "pytorch_model.bin" && HubReference.Relative(file.Remote) &&
            (file.Remote.EndsWith(".ckpt", StringComparison.OrdinalIgnoreCase) ||
             file.Remote.EndsWith(".pt", StringComparison.OrdinalIgnoreCase) ||
             file.Remote.EndsWith(".pth", StringComparison.OrdinalIgnoreCase))) return true;
        if (file.Name == "codec.safetensors" && file.TensorPrefix == "audio_tokenizer." &&
            file.Remote == "audio_tokenizer/model.safetensors") return true;
        if (file.Remote == file.Name) return Metadata.Contains(file.Name) || WeightFile().IsMatch(file.Name)
            || file.Name == "model_index.json";
        if (file.Remote == LocalVocabulary.Compatibility + file.Name)
            return CompatibilityMetadata(file.Name) || PieceMetadata(file.Name);
        if (file.Remote.EndsWith(".safetensors", StringComparison.Ordinal) && HubReference.Relative(file.Remote)
            && file.Name.EndsWith(".safetensors", StringComparison.Ordinal) && WeightFile().IsMatch(file.Name)) return true;
        return LocalComponentName(file.Remote) == file.Name;
    }

    internal static bool IsWeight(PipelineFile file) => file.Name.EndsWith(".safetensors", StringComparison.Ordinal) ||
        file.Name.EndsWith(".bin", StringComparison.Ordinal) || IsConverted(file.Name) || IsGguf(file) ||
        file.Checkpoint != null && ComponentCheckpoint.Gguf(file.Name);

    internal static bool IsCheckpointSource(PipelineFile file) => IsWeight(file) && IsAllowed(file);
}
