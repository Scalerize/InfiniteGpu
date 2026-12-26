using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Language.Transformer;
using InfiniteGPU.Pipelines.Runtime;
using InfiniteGPU.Pipelines.Text;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Vision;

/// <summary>One-pass stages exchange visual patches or text activations. Multiple tokens use the existing KV decoder.</summary>
internal sealed partial class GatedVisionLanguage(StageContext stage, GatedDecoderGeometry model)
{
    internal PipelineReply Run()
    {
        model.Validate();
        bool omitted = OptionalImage.Omitted(stage, model.Embedding, checked(model.Projection + 1));
        if (omitted && !stage.Runs(model.Embedding)) return new(Format: "igpa");
        var text = model.TextConfig;
        var decoder = new GatedDecoder(stage.Weights, text);
        Tensor? current = null;
        bool video = stage.Task == "video-text-to-text";
        bool adaptive = video || stage.Task == "image-text-to-text" && stage.Limits.InputGridRows > 0;
        MediaSpan[] media = [];
        if (!omitted && adaptive && stage.Start <= model.Embedding)
        {
            (current, media) = Media(decoder, video);
            if (!stage.Runs(model.Embedding)) return new(Format: "igpa");
        }
        else if (!omitted && !stage.First)
        {
            using var source = new ActivationStream(stage, false);
            var limit = stage.Start > model.Embedding || model.VisionConfig is not { } towerConfig
                ? ActivationLimit.Floats(2, text.MaxPositionEmbeddings, text.HiddenSize)
                : stage.Start == model.Embedding
                    ? ActivationLimit.Floats(2, towerConfig.Tokens, text.HiddenSize)
                    : ActivationLimit.Floats(2, towerConfig.Patches, towerConfig.HiddenSize);
            bool legacy = stage.Start <= model.Embedding && OptionalImage.Legacy(stage);
            var input = legacy ? source.Read(1)[0] : source.ReadBounded(limit)[0];
            source.ExpectEnd();
            if (input.dtype == ScalarType.Float32) current = input;
            else if (!legacy ||
                input.dtype != ScalarType.Int32 || input.shape is not [1] ||
                input.item<int>() != 0) throw new InvalidDataException("Invalid media activation.");
        }
        if (!omitted && !adaptive && stage.Start < model.Embedding && model.VisionConfig is { } vision)
        {
            var tower = new AxialPatchTower(stage, vision);
            if (stage.First && stage.Task == "image-text-to-text" && File.Exists(Path.Combine(stage.Directory, "input.image")))
                current = tower.Input();
            if (current is not null)
            {
                current = tower.Encode(current);
                if (stage.Runs(model.Embedding - 1)) current = decoder.NormalizeEmbedding(current);
            }
            if (stage.End <= model.Embedding) return Send(current ?? tensor(new int[] { 0 }));
        }

        using var tokenizer = stage.Runs(model.Embedding) || stage.Last
            ? new CheckpointTokenizer(stage.Model, stage.Directory) : null;
        if (stage.Runs(model.Embedding))
        {
            if (!adaptive && current is not null)
            {
                if (current.shape is not [var patches, var channels] ||
                    patches != model.VisionConfig?.Tokens || channels != text.HiddenSize)
                    throw new InvalidDataException("Invalid projected image tokens.");
                media = [new(checked((int)patches), -1)];
            }
            var layout = MediaLayout.ForGated(model, video ? VideoFrames : 0, stage.Limits.InputGridRows);
            string prompt = stage.Parameters.Inputs.TryGetValue("prompt", out var question) ? question.GetString() ?? "" : "";
            var ids = MediaPromptTokens.Encode(tokenizer!, layout, prompt, text.VocabSize, media);
            // Partial streaming is a per-matrix decision for a single pass. The KV
            // decoder receives a separate all-or-nothing budget for a feedback loop.
            if (stage.Last && (stage.StreamFromBytes == 0 || stage.Parameters.Pipeline.MaxNewTokens > 1))
            {
                var config = DecoderConfig.FromGated(text, stage.Weights.Slices);
                return DenseGenerator.Generate(stage, config, tokenizer!, ids, "model.", current, layout.Token);
            }
            var tokens = stage.Weights.Lookup(GatedDecoderGeometry.Language + "embed_tokens", ids);
            var embedded = decoder.NormalizeEmbedding(tokens);
            int offset = 0;
            foreach (var span in media)
            {
                embedded.narrow(0, span.Start, span.Rows).copy_(current!.narrow(0, offset, span.Rows));
                offset += span.Rows;
            }
            current = embedded;
        }

        if (stage.Parameters.Pipeline.MaxNewTokens != 1)
            throw new InvalidDataException("Autoregressive generation requires a complete feedback path.");
        if (current is null || current.shape is not [var count, var width] || width != text.HiddenSize ||
            count < 1 || count > text.MaxPositionEmbeddings)
            throw new InvalidDataException("Invalid gated decoder activation.");
        int start = Math.Max(0, stage.Start - model.Embedding - 1);
        int end = Math.Min(text.NumHiddenLayers, stage.End - model.Embedding - 1);
        if (start < end)
            current = decoder.Transform(current, new(start, end - start), 0, null, stage.Cancellation);
        if (!stage.Last) return Send(current);
        var final = decoder.FinalNorm(current.narrow(0, count - 1, 1));
        var scores = decoder.Scores(final, stage.Cancellation);
        var (maximum, best) = scores.view(-1).max(0);
        if (!float.IsFinite(maximum.item<float>())) throw new ArithmeticException("Invalid decoder score.");
        int id = checked((int)best.item<long>());
        var generation = Configuration.ReadOrDefault<DenseGenerator.EndTokens>(stage.Model, "generation_config.json");
        var eos = new DenseGenerator.EndTokens { EosTokenId = text.EosTokenId ?? default };
        string value = eos.IsEnd(id) || generation.IsEnd(id) ? "" : tokenizer!.Decode([id]).Trim();
        return new(Text: value, InputUnits: checked((int)count), OutputUnits: 1);
    }

    private PipelineReply Send(Tensor value)
    {
        if (stage.Last) throw new InvalidDataException("Incomplete image prompt.");
        using var output = new ActivationStream(stage, true);
        output.Write(value);
        return new(Format: "igpa");
    }
}
