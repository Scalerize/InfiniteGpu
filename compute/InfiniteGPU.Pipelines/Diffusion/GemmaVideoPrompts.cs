using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;
using InfiniteGPU.Pipelines.Text;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Diffusion;

internal sealed class GemmaVideoPrompts(StageContext stage, PromptTower text, LtxGeometry model)
{
    internal int Layers => text.NumHiddenLayers;
    private int Width => text.HiddenSize;
    private int Maximum => Math.Min(stage.Limits.DiffusionTextLength, LtxGeometry.MaximumPrompt);
    private int Length => model.SequenceLength(Maximum);
    private int Tile => stage.Limits.PrefillChunkTokens;

    internal Tensor[] Read(ActivationStream input, int done)
    {
        if (done == Layers + 1)
        {
            var video = ActivationLimit.Floats(3, 2L * Length, model.Width);
            var conditions = model.WorldChannels != 0 ? input.ReadBounded(video) :
                input.ReadBounded(video, ActivationLimit.Floats(3, 2L * Length, model.AudioWidth));
            Check(conditions);
            return conditions;
        }
        if ((uint)done > (uint)Layers) throw new InvalidDataException("Invalid language stage.");
        long fields = text.Fields(done);
        var limit = ActivationLimit.Floats(3, Maximum, fields);
        var state = input.ReadBounded(limit, limit);
        foreach (var t in state)
            if (t.shape is not [1, var length, var width] || length < 1 || length > Maximum || width != fields)
                throw new InvalidDataException("Invalid language features.");
        return state;
    }

    internal void Check(Tensor[] conditions)
    {
        if (conditions.Length != (model.WorldChannels != 0 ? 1 : 2) ||
            conditions[0].shape is not [2, var first, var width] || first != Length || width != model.Width ||
            conditions.Length == 2 && (conditions[1].shape is not [2, var second, var sound] ||
                second != Length || sound != model.AudioWidth))
            throw new InvalidDataException("Invalid video and audio prompt states.");
    }

    private Tensor[] Embed()
    {
        using var tokenizer = new CheckpointTokenizer(stage.Model, stage.Directory);
        using var table = stage.Weights.Section("text_encoder.embed_tokens.");
        Tensor Encode(string prompt)
        {
            var tokens = tokenizer.Ids(prompt.Trim(), special: true);
            if (tokens.Length > Maximum) tokens = tokens[..Maximum];
            if (tokens.Length == 0) throw new InvalidDataException("Expected a text encoder beginning-of-sequence token.");
            return table.Lookup("text_encoder.embed_tokens", tokens)
                .mul_(text.EmbeddingScale).unsqueeze(0);
        }
        string Field(string name) => stage.Parameters.Inputs.ContainsKey(name) ? stage.Text(name) : "";
        string negative = model.WorldChannels != 0 && !stage.Parameters.Inputs.ContainsKey("negative_prompt")
            ? "worst quality, inconsistent motion, blurry, jittery, distorted" : Field("negative_prompt");
        return [Encode(Field("prompt")), Encode(negative)];
    }

    internal Tensor[] Encode()
    {
        using var scope = NewDisposeScope();
        int start = Math.Max(0, stage.Start - 1), end = Math.Min(Layers, stage.End - 1);
        Tensor[] state;
        if (stage.First) state = Embed();
        else
        {
            using var input = new ActivationStream(stage, false);
            state = Read(input, start);
            input.ExpectEnd();
        }
        for (int i = 0; i < state.Length && start < end; ++i)
        {
            using var capture = NewDisposeScope();
            using var previous = state[i];
            var history = empty([1, previous.size(1), text.Fields(end)], dtype: ScalarType.Float32);
            long retained = (start + 1L) * Width;
            history.narrow(2, 0, retained).copy_(previous.narrow(2, 0, retained));
            if (text.Unified is { } tower) UnifiedPromptTower.Transform(stage, tower, previous, start, end, history);
            else
            {
                var active = previous.narrow(2, (long)start * Width, Width).contiguous();
                VideoFeatureTower.Transform(stage, text.Causal!, active, start, end, history);
            }
            state[i] = history.MoveToOuterDisposeScope();
        }
        if (stage.Runs(Layers + 1)) state = Connect(state);
        foreach (var t in state) t.MoveToOuterDisposeScope();
        return state;
    }

    private Tensor[] Connect(Tensor[] captures)
    {
        using var scope = NewDisposeScope();
        using var weights = stage.Weights.Component("connectors", stage.MultiBlockStage);
        var ops = new LtxAttention(weights, Tile, stage.Cancellation);
        var states = captures.Select(t =>
            LtxAttention.Rms(t.view(1, t.size(1), Layers + 1, Width), 3).transpose(2, 3).flatten(2)).ToArray();
        Tensor Process(string role, int width, int heads, int count)
        {
            using var stream = NewDisposeScope();
            string stem = role + "_connector.";
            var registers = weights[stem + "learnable_registers"];
            var hidden = registers.repeat([Length / model.Registers, 1]).unsqueeze(0).repeat([2, 1, 1]);
            for (int i = 0; i < states.Length; ++i)
            {
                using var branch = NewDisposeScope();
                // Only real token positions are projected. Learned registers
                // fill the remaining positions after the left padding is removed.
                var scaled = states[i] * Math.Sqrt((double)width / Width);
                var projected = weights.Linear(scaled, role + "_text_proj_in");
                hidden.narrow(0, i, 1).narrow(1, 0, projected.size(1)).copy_(projected);
            }
            var rotation = LtxRotation.Create(arange(Length, dtype: ScalarType.Float32).unsqueeze(1) / 4096, width, heads);
            for (int layer = 0; layer < count; ++layer)
            {
                using var block = NewDisposeScope();
                string path = $"{stem}transformer_blocks.{layer}.";
                var normalized = LtxAttention.Rms(hidden);
                hidden.add_(ops.Attend(normalized, normalized, path + "attn1.", heads, rotation));
                ops.Feed(hidden, path);
            }
            return LtxAttention.Rms(hidden).MoveToOuterDisposeScope();
        }
        var video = Process("video", model.Width, model.Heads, model.Connectors);
        if (model.WorldChannels != 0) return [video.MoveToOuterDisposeScope()];
        var audio = Process("audio", model.AudioWidth, model.AudioHeads, model.AudioConnectors);
        return [video.MoveToOuterDisposeScope(), audio.MoveToOuterDisposeScope()];
    }
}
