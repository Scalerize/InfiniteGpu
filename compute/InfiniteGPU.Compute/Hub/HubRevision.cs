using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.Compute.Hub;

public sealed partial record HubRevision(string Repository, string Commit, bool Sharded, DecoderConfig Config)
{
    public static bool ValidName(string? repository) => HubReference.Repository(repository);
    public static bool ValidCommit(string? revision) => HubReference.Commit(revision);
    public HubReadPolicy ReadPolicy { get; init; } = new();
    public GgufSource? Gguf { get; init; }
    public PipelineFile[]? Sources { get; init; }
    /// <summary>Earlier torch.save readers can shift a storage past the 4 GiB boundary.
    /// Recompute eligibility from the immutable sources on every assignment.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool RequiresZip64Reader => PipelineFile.RequiresZip64Reader(Sources);
    public bool CompatibleTokenizer { get; init; }
    public long VocabularyBytes { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? VocabularyDigest { get; init; }

    // Converted files may need a transpose or have noncontiguous storage. Their
    // complete tensors still support normal phases, but not raw row offsets.
    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasNativeRows => Gguf != null || Sources == null ||
        Sources.All(file => file.Name.EndsWith(".safetensors", StringComparison.Ordinal));

    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasTensorRanges => HasNativeRows || Sources is { Length: > 0 } &&
        Sources.All(file => file.Name.EndsWith(".safetensors", StringComparison.Ordinal) ||
            file.TorchRows && file.Name.EndsWith(".bin", StringComparison.Ordinal));

    internal void ValidateRanges(StageDefinition stage)
    {
        if (stage.Layers.Slice != null && !HasTensorRanges)
            throw new InvalidDataException("Checkpoint does not support tensor ranges.");
    }

    public void Validate()
    {
        if (!HubLocation.Valid(Repository) || !ValidCommit(Commit)) throw new InvalidDataException("A pinned public repository is required.");
        if (VocabularyBytes < 0 || ReadPolicy is not { MaxFiles: > 0, MaxHeaderBytes: > 0, MaxMetadataBytes: > 0 } ||
            VocabularyBytes > ReadPolicy.MaxMetadataBytes ||
            VocabularyDigest is { } digest && (digest.Length != 64 || !digest.All(char.IsAsciiHexDigit)) ||
            Sources is { } sources && (sources.Length == 0 || sources.Length > ReadPolicy.MaxFiles ||
                !sources.All(RepositoryFiles.IsCheckpointSource))) throw new InvalidDataException("Invalid checkpoint references.");
        Config.Validate();
        if (SentencePiece != null && BytePairs != null || (SentencePiece != null || BytePairs != null) &&
            (CompatibleTokenizer || Gguf != null))
            throw new InvalidDataException("Multiple tokenizer sources.");
        SentencePiece?.Validate(ReadPolicy.MaxMetadataBytes, VocabularyBytes);
        BytePairs?.Validate(ReadPolicy.MaxMetadataBytes, VocabularyBytes);
        if ((Config.Storage?.IsGguf == true) != (Gguf != null)) throw GgufHeader.Invalid();
        Gguf?.Validate(this);
    }

    internal bool IsWeightFile(string file) => Gguf != null ? Gguf.Find(file) != null : Sources is { } sources
        ? sources.Any(f => f.Name == file)
        : SafeTensorArchive.IsShardName(file);

    internal Uri File(string file)
    {
        Validate();
        if (file == "tokenizer.json" && CompatibleTokenizer) file = LocalVocabulary.Compatibility + file;
        else if (file is not ("config.json" or "generation_config.json" or "tokenizer.json" or "model.safetensors.index.json"))
        {
            if (!IsWeightFile(file)) throw new InvalidDataException("Unsupported model file.");
            if (Gguf != null) file = Gguf.Find(file)!.Remote;
            else if (Sources != null) file = Sources.Single(s => s.Name == file).Remote;
        }
        return HubLocation.Parse(Repository).Resolve(Commit, file);
    }
}
