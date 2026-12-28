namespace InfiniteGPU.Compute.Hub;

public sealed record PipelineFile(string Remote, string Name, long Bytes, string? Digest)
{
    // The pinned, normalized name identifies the actual reader. A .pt, .pth or
    // .ckpt source also becomes .bin. Only a single file spanning the ZIP32
    // boundary can contain a storage whose local header itself needs 64 bits.
    public static bool RequiresZip64Reader(IEnumerable<PipelineFile>? files) =>
        files?.Any(f => f.Bytes > uint.MaxValue && f.Name.EndsWith(".bin", StringComparison.Ordinal)) == true;

    internal byte[]? Content { get; init; }
    // Generated from a checkpoint header. The stage writes it locally, but the model's
    // advertised source size already includes these bytes in the original container.
    [System.Text.Json.Serialization.JsonInclude]
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    internal bool Embedded { get; init; }
    [System.Text.Json.Serialization.JsonInclude]
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    internal byte[]? CheckpointHeader { get; init; }
    // Recorded per shard by inspection and independently checked against the
    // pinned torch.save directory and tensor strides on each provider.
    [System.Text.Json.Serialization.JsonInclude]
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    internal bool TorchRows { get; init; }
    public ComponentSource? Component { get; init; }
    internal string? TensorPrefix { get; init; }
    // Chosen by trusted import code, never deserialized from a model or a network job.
    internal ComponentCheckpoint? Checkpoint { get; init; }
    internal bool ComponentVocabulary { get; init; }
    internal bool IsDescription => Embedded && Name is "model_index.json" or "text_encoder.config.json" or "text_encoder_2.config.json"
        or "transformer.config.json" or "transformer_2.config.json" or "vae.config.json" or "scheduler_config.json"
        or DenoisingPlan.Name;
}
