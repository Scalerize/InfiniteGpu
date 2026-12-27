using System.Text.Json;
using System.Text.Json.Nodes;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Compute.Models;

/// <summary>Verified operator family and output heads for one immutable checkpoint.</summary>
public sealed partial record TensorProgram(string Implementation, string[] Tasks)
{
    internal OperatorKey BlockOperator => new("infinitegpu.native", Implementation, 1);
    public bool Supports(string task) => Array.IndexOf(Tasks, task) >= 0;
    public const string MissingTokenizer = "The model needs a tokenizer. Choose a repository with the tokenizer files.";
    public const string MissingMask = "Word prediction needs a masked-language head and its mask token in the tokenizer.";
    public const string MissingLabelRoles = "For zero-shot classification, choose a sequence classifier with identifiable entailment and contradiction labels.";
    public const string UnsupportedActivation = "The text encoder declares an unsupported activation. Import its original graph to supply that operation.";
    public const string Missing = "This repository contains weights without a model description. Choose a model with a configuration or an ONNX graph.";
    public const string Unknown = "This model describes operations the C# worker cannot execute yet.";
    public const string Incomplete = "The model description and its weights do not match. Choose a complete checkpoint.";
    public const string Graph = "This model includes an ONNX graph. Import the graph to use its tensor inputs.";
    public const string WrongTask = "The selected task requires output weights this model does not provide.";
}

public sealed record CheckpointBinding(TensorProgram Program, PipelineNetwork Network, byte[]? ResolvedConfig)
{
    internal DecoderConfig? Decoder { get; init; }

    internal CheckpointBinding WithGrid(GridPrompt grid)
    {
        var config = JsonNode.Parse(ResolvedConfig ?? throw new InvalidDataException(TensorProgram.Missing))!.AsObject();
        config["grid_prompt"] = JsonSerializer.SerializeToNode(grid, HybridModel.Options);
        return this with
        {
            Network = Network with { GridPrompt = grid },
            ResolvedConfig = JsonSerializer.SerializeToUtf8Bytes(config)
        };
    }

    internal CheckpointBinding WithHybrid(HybridPipeline path)
    {
        var config = JsonNode.Parse(ResolvedConfig ?? throw new InvalidDataException(TensorProgram.Missing))!.AsObject();
        config["hybrid"] = JsonSerializer.SerializeToNode(path.Model, HybridModel.Options);
        return this with
        {
            Network = path.Network() with { PackedRows = Network.PackedRows },
            ResolvedConfig = JsonSerializer.SerializeToUtf8Bytes(config)
        };
    }
}

/// <summary>
/// Match tensor roles and dimensions before reserving work. A repository name is never part of a match.
/// The description supplies operations that cannot be inferred from tensors, such as activation, stride and heads.
/// </summary>
public sealed partial class TensorSchema
{
    private readonly Dictionary<string, WeightSlice> _tensors;
    private readonly JsonElement _config;
    private readonly string _declared;
    private JsonObject? _resolved;
    private DecoderConfig? _decoder;

    private TensorSchema(JsonElement config, IReadOnlyCollection<WeightSlice> tensors)
    {
        if (config.ValueKind != JsonValueKind.Object || !config.EnumerateObject().Any())
            throw new NotSupportedException(TensorProgram.Missing);
        _config = config;
        _declared = config.TryGetProperty("model_type", out var type) && type.ValueKind == JsonValueKind.String
            ? type.GetString()! : "";
        _tensors = new(tensors.Count, StringComparer.Ordinal);
        foreach (var t in tensors)
            if (!_tensors.TryAdd(t.Name, GgmlRows.Logical(t))) throw new NotSupportedException(TensorProgram.Incomplete);
    }

    public static CheckpointBinding Bind(JsonElement description, IReadOnlyCollection<WeightSlice> tensors,
        JsonElement? audioCodec = null)
    {
        var schema = new TensorSchema(description, tensors);
        if (DiffusionArchitecture.IsManifest(description))
            return schema.Diffusion();
        if (GroupedCheckpoint.HasPacked(description, schema._tensors.Values))
            return GroupedCheckpoint.Bind(description, schema._tensors, audioCodec);
        if (DecoderConfig.BindLatent(description, schema._tensors) is { } latent)
        {
            if (schema.BindGrid(latent) is { } grid) return grid;
            var causal = new PipelineNetwork(PipelineFamily.Causal, latent.NumHiddenLayers, latent.HiddenSize,
                latent.IntermediateSize, latent.NumAttentionHeads, latent.MaxPositionEmbeddings)
                { LanguageRoot = latent.Tower, Latent = latent.Latent };
            return new(new(latent.ModelType, ["text-generation"]), causal, null) { Decoder = latent };
        }
        if (schema.BindImageWeights() is { } picture) return picture;
        if (DecoderConfig.BindStateSpace(description, schema._tensors) is { StateSpace: { } state } recurrent)
        {
            var causal = new PipelineNetwork(PipelineFamily.Causal, recurrent.NumHiddenLayers, recurrent.HiddenSize,
                recurrent.IntermediateSize, recurrent.NumAttentionHeads, recurrent.MaxPositionEmbeddings)
                { LanguageRoot = new(state.Root, WeightLayout.Output) };
            return new(new(SelectiveStateGeometry.Implementation, ["text-generation"]), causal, null) { Decoder = recurrent };
        }
        if (DecoderConfig.TryFromDelta(description, tensors) is { } delta)
        {
            if (schema.BindGrid(delta) is { } visual) return visual;
            var causal = new PipelineNetwork(PipelineFamily.Causal, delta.NumHiddenLayers, delta.HiddenSize,
                delta.IntermediateSize, delta.NumAttentionHeads, delta.MaxPositionEmbeddings);
            return new(new("gated_delta", ["text-generation"]), causal, null) { Decoder = delta };
        }
        if (DecoderConfig.BindExperts(description, schema._tensors) is { } experts) return experts;
        var program = schema.HybridProgram(audioCodec) ?? schema.GatedDecoder() ?? schema.Zipformer() ?? schema.SpatialFlow() ??
            schema.Triplane() ?? schema.RecurrentVideo() ?? schema.DualAttention() ?? schema.Composite() ?? schema.Speech() ??
            schema.Vision() ?? schema.Text();
        if (program is null) return schema.BindLayers() ?? throw new NotSupportedException(TensorProgram.Unknown);
        if (schema._declared != program.Implementation) schema.Resolved["model_type"] = program.Implementation;
        byte[]? content = schema._resolved == null ? null : JsonSerializer.SerializeToUtf8Bytes(schema._resolved);
        var config = content == null ? description : JsonSerializer.Deserialize<JsonElement>(content);
        var network = PipelineNetwork.FromConfig(config);
        if (network.Family == PipelineFamily.Sequence)
            network = network with { SequenceTables = schema.BindSequenceTables(config, program, network) };
        if (network.Family == PipelineFamily.Encoder && program.Supports("fill-mask") &&
            MaskedTokenHead.Resolve(schema.Has) is { Tied: true })
            network = network with { TiedOutputEmbedding = true };
        if (network.Family == PipelineFamily.Whole && !DecoderConfig.Supports(program.Implementation)) throw new NotSupportedException(TensorProgram.Incomplete);
        if (network.PatchPrompt != null)
        {
            var decoder = DecoderConfig.Parse(JsonSerializer.SerializeToUtf8Bytes(config.GetProperty("text_config")));
            return new(program, network, content) { Decoder = decoder.BindWeights(tensors) };
        }
        return new(program, network, content) { Decoder = schema._decoder };
    }

    private JsonObject Resolved => _resolved ??= JsonNode.Parse(_config.GetRawText())!.AsObject();
    private bool Has(string key) => _tensors.ContainsKey(key);
    private bool AnyEnding(string suffix) => _tensors.Keys.Any(k => k.EndsWith(suffix, StringComparison.Ordinal));
    private string? Prefix(string suffix)
    {
        foreach (var name in _tensors.Keys)
            if (name.EndsWith(suffix, StringComparison.Ordinal)) return name[..^suffix.Length];
        return null;
    }

    private long[] Shape(string name, int rank)
    {
        if (!_tensors.TryGetValue(name, out var item) || item.Dimensions.Length != rank ||
            item.Dimensions.Any(d => d < 1 || d > int.MaxValue))
            throw new NotSupportedException(TensorProgram.Incomplete);
        return item.Dimensions;
    }

    private void Matrix(string name, long rows, long columns)
    {
        var shape = Shape(name, 2);
        if (shape[0] != rows || shape[1] != columns) throw new NotSupportedException(TensorProgram.Incomplete);
    }

    private void Dimension(string name, long actual)
    {
        if (actual is <= 0 or > int.MaxValue) throw new NotSupportedException(TensorProgram.Incomplete);
        if (!_config.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null)
            Resolved[name] = (int)actual;
        else if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out int n) || n != actual)
            throw new NotSupportedException(TensorProgram.Incomplete);
    }

    private int Number(string name, int fallback = 0) =>
        _config.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int n)
            ? n : fallback;

    private int Count(string root, string suffix)
    {
        int count = 0;
        foreach (var key in _tensors.Keys)
        {
            if (!key.StartsWith(root, StringComparison.Ordinal) || !key.EndsWith(suffix, StringComparison.Ordinal)) continue;
            int length = key.Length - root.Length - suffix.Length;
            if (length > 0 && int.TryParse(key.AsSpan(root.Length, length), out int index) && index >= 0) count++;
        }
        if (count == 0) throw new NotSupportedException(TensorProgram.Incomplete);
        for (int i = 0; i < count; i++)
            if (!Has($"{root}{i}{suffix}")) throw new NotSupportedException(TensorProgram.Incomplete);
        return count;
    }

    private void Attention(string key, long width)
    {
        int heads = Number(key);
        if (heads < 1 || width % heads != 0) throw new NotSupportedException(TensorProgram.Incomplete);
    }

    private static TensorProgram Model(string implementation, params string[] tasks) => new(implementation, tasks);
}
