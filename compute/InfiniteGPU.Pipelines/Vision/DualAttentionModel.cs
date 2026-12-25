using System.Text.Json;
using System.Text.Json.Serialization;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;
using InfiniteGPU.Pipelines.Text;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Vision;

internal sealed record DualAttentionConfiguration(DualAttentionGeometry DualAttention, SequenceConfiguration TextConfig);

/// <summary>Expand declarative processor prompts only. Values are plain text and never evaluated.</summary>
internal sealed record DualAttentionPrompts
{
    [JsonPropertyName("task_prompts_without_inputs")] public Dictionary<string, string>? Fixed { get; init; }
    [JsonPropertyName("task_prompts_with_input")] public Dictionary<string, string>? Templates { get; init; }

    internal string Expand(string request)
    {
        string prompt = request.Length == 0 ? "<CAPTION>" : request;
        if (Fixed != null && Fixed.TryGetValue(prompt, out var exact) && !string.IsNullOrWhiteSpace(exact)) return exact;
        if (Templates != null)
            foreach (var (symbol, template) in Templates)
            {
                if (string.IsNullOrEmpty(symbol) || !prompt.StartsWith(symbol, StringComparison.Ordinal)) continue;
                const string parameter = "{input}";
                int index = template?.IndexOf(parameter, StringComparison.Ordinal) ?? -1;
                if (index < 0 || template!.LastIndexOf(parameter, StringComparison.Ordinal) != index)
                    throw new InvalidDataException("A processor prompt must contain one text placeholder.");
                return string.Concat(template.AsSpan(0, index), prompt.AsSpan(symbol.Length),
                    template.AsSpan(index + parameter.Length));
            }
        // Earlier processors ship their task names without a serialized dictionary.
        return prompt switch
        {
            "<CAPTION>" => "What does the image describe?",
            "<OCR>" => "What is the text in the image?",
            "<OD>" => "Locate the objects with category name in the image.",
            _ => prompt
        };
    }
}

/// <summary>Project image features, encode the combined image and text prompt, then generate
/// with the same cross-attention and KV cache as text-only encoder-decoder models.</summary>
internal sealed class DualAttentionModel(StageContext stage, DualAttentionConfiguration config)
{
    internal PipelineReply Run()
    {
        using var scope = NewDisposeScope();
        using var stream = File.OpenRead(Path.Combine(stage.Model, "preprocessor_config.json"));
        using var processor = JsonDocument.Parse(stream);
        var model = config.DualAttention.WithProcessor(processor.RootElement);
        if (stage.Start < 0 || stage.Start >= model.Blocks || stage.End <= stage.Start ||
            stage.Last != stage.Runs(model.Blocks - 1) || stage.Limits.PrefillChunkTokens < 1)
            throw new InvalidDataException("Invalid dual attention partition.");
        if (Math.Max(model.Height, model.Width) > stage.Limits.MaxImageSide ||
            (long)model.Height * model.Width > stage.Limits.MaxImagePixels)
            throw new InvalidDataException("Image exceeds processor limits.");

        Tensor state = Input(model);
        if (stage.Start < model.Projection)
        {
            var next = new DualAttentionEncoder(stage, model).Transform(state);
            state.Dispose();
            state = next;
        }
        if (stage.Runs(model.Projection))
        {
            var next = new DualAttentionProjection(stage.Weights, model).Project(state);
            state.Dispose();
            state = next;
        }
        if (stage.End <= model.Embedding) return Send(state);

        var transformer = new SequenceTransformer(stage, config.TextConfig with
        {
            Prefix = model.Text.Prefix, OutputPrefix = model.Text.OutputPrefix, PositionOffset = model.Text.PositionOffset,
            NormalizeBefore = model.Text.PreNorm
        });
        using var tokenizer = stage.Runs(model.Embedding) || stage.Last
            ? new CheckpointTokenizer(stage.Model, stage.Directory) : null;
        if (stage.Runs(model.Embedding))
        {
            using var batch = NewDisposeScope();
            var prompts = processor.RootElement.Deserialize<DualAttentionPrompts>() ?? new();
            string request = stage.Parameters.Inputs.TryGetValue("prompt", out var question) ? question.GetString() ?? "" : "";
            long[] ids = tokenizer!.Ids(prompts.Expand(request), true);
            if (ids.Length == 0 || ids.Length > model.Text.Positions - model.ImageTokens ||
                ids.Length > stage.Limits.MaxQuestionTokens || ids.Any(id => (ulong)id >= (ulong)model.Text.Vocabulary))
                throw new InvalidDataException("Prompt exceeds available image and text context.");
            var combined = cat([state, transformer.Tokens(ids, true)], 1);
            state.Dispose();
            state = transformer.Position(combined, true, 0).MoveToOuterDisposeScope();
        }
        var encoded = transformer.Encode(state, model.Encoder);
        state.Dispose();
        if (!stage.Last) return Send(encoded);

        var tokens = transformer.Generate(encoded, stage.Parameters.Pipeline.MaxNewTokens);
        return new(Text: tokenizer!.Decode(tokens, skipSpecial: false).Trim(),
            InputUnits: checked((int)encoded.size(1)), OutputUnits: tokens.Length);
    }

    private Tensor Input(DualAttentionGeometry model)
    {
        using var scope = NewDisposeScope();
        if (stage.First)
        {
            var processor = new ImageProcessor(stage);
            Tensor image;
            if (processor.Settings.DoResize) image = processor.Load(model.Width, targetHeight: model.Height);
            else
            {
                using var stream = File.OpenRead(Path.Combine(stage.Directory, "input.image"));
                using var pixels = processor.Decode(stream);
                if (pixels.Width != model.Width || pixels.Height != model.Height)
                    throw new InvalidDataException("The image must already match the processor size when resizing is disabled.");
                image = processor.Process(pixels, model.Width, targetHeight: model.Height);
            }
            if (!image.shape.AsSpan().SequenceEqual([1L, 3, model.Height, model.Width])) throw Invalid();
            return image.permute(0, 2, 3, 1).MoveToOuterDisposeScope();
        }
        using var source = new ActivationStream(stage, false);
        var state = source.Read(1)[0];
        source.ExpectEnd();
        if (state.dtype != ScalarType.Float32) throw Invalid();
        if (stage.Start <= model.Projection)
        {
            var map = model.After(stage.Start - 1);
            if (!state.shape.AsSpan().SequenceEqual([1L, map.Height, map.Width, map.Channels])) throw Invalid();
        }
        else if (state.shape is not [1, var length, var width] || width != model.Text.Width ||
            (stage.Start == model.Embedding ? length != model.ImageTokens :
                length <= model.ImageTokens || length > model.Text.Positions))
            throw Invalid();
        return state.MoveToOuterDisposeScope();

        static InvalidDataException Invalid() => new("Invalid image and language activation.");
    }

    private PipelineReply Send(Tensor state)
    {
        using var output = new ActivationStream(stage, true);
        output.Write(state);
        return new(Format: "igpa");
    }
}
