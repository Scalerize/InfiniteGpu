using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Language.Transformer;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Text;

/// <summary>Reuse the node's decoder, fused projections, rotation table, KV cache and row-wise embedding reads.</summary>
internal static class DenseGenerator
{
    internal static PipelineReply Text(StageContext stage, DecoderConfig config)
    {
        using var tokenizer = new CheckpointTokenizer(stage.Model, stage.Directory);
        var ids = tokenizer.Ids(stage.Text("prompt"), true).Select(id => checked((int)id)).ToArray();
        return Generate(stage, config, tokenizer, ids, "model.");
    }

    internal static PipelineReply Generate(StageContext stage, DecoderConfig config, CheckpointTokenizer tokenizer,
        int[] tokens, string prefix, Tensor? patches = null, int placeholder = -1, RotaryGridMap? coordinates = null)
    {
        config.Validate();
        int max = Math.Min(config.MaxPositionEmbeddings - tokens.Length + 1, stage.Parameters.Pipeline.MaxNewTokens);
        if (tokens.Length == 0 || max < 1) throw new InvalidDataException("Prompt exceeds model positions.");
        var memory = new Workload(checked(tokens.Length + max - 1), Math.Min(tokens.Length, stage.Limits.PrefillChunkTokens),
            SourceWeightBytes: config.SourceWeightBytes, InferenceOnly: true) { StreamWeights = stage.StreamDecoder };
        var definition = new StageDefinition(config, memory, new LayerRange(0, config.NumHiddenLayers));
        if (patches is not null) stage.Weights.ReleaseBuffers();
        var weights = config.Tower != null || config.Delta != null || prefix == "model." ? stage.Weights.Source : new TextWeights(stage.Weights.Source, prefix);
        var session = Guid.NewGuid();
        var generation = Configuration.ReadOrDefault<EndTokens>(stage.Model, "generation_config.json");
        var decoder = new DecoderStage(definition, weights, definition.PeakBytes, ct: stage.Cancellation);
        try
        {
            DecoderReply Next(int[] ids, int position) => decoder.RunAsync(new DecoderRequest(DecoderOp.Decode,
                session, position, Tokens: ids), stage.Cancellation).GetAwaiter().GetResult();
            var reply = decoder.PrefillPrompt(session, tokens, placeholder, patches, stage.Cancellation, coordinates);
            var result = new List<long>();
            int used = 0;
            while (used < max)
            {
                used++;
                if (config.IsEnd(reply.TokenId) || generation.IsEnd(reply.TokenId)) break;
                result.Add(reply.TokenId);
                if (used < max) reply = Next([reply.TokenId], tokens.Length + used - 1);
            }
            return new(Text: tokenizer.Decode(result).Trim(), InputUnits: tokens.Length, OutputUnits: used);
        }
        finally { decoder.DisposeAsync().GetAwaiter().GetResult(); }
    }

    private sealed class TextWeights(IWeights source, string prefix) : IWeights
    {
        public WeightSlice Resolve(string name)
        {
            string key = name.StartsWith("model.", StringComparison.Ordinal) ? prefix + name[6..] : name;
            return source.Resolve(key) with { Name = name };
        }
    }

    internal sealed record EndTokens
    {
        public System.Text.Json.JsonElement EosTokenId { get; init; }
        public bool IsEnd(int id) => EosTokenId.ValueKind switch
        {
            System.Text.Json.JsonValueKind.Number => EosTokenId.GetInt32() == id,
            System.Text.Json.JsonValueKind.Array => EosTokenId.EnumerateArray().Any(v => v.GetInt32() == id),
            _ => false
        };
    }
}
