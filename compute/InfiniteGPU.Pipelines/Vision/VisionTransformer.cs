using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Language.Transformer;
using InfiniteGPU.Pipelines.Runtime;
using InfiniteGPU.Pipelines.Text;
using TorchSharp;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Vision;

internal sealed partial class VisionTransformer(StageContext stage, VisionConfiguration config, string? prefix = null)
{
    private readonly ModelWeights _weights = stage.Weights;
    private readonly string _root = prefix ?? config.PatchVideo?.Root ?? config.PatchImage?.Root ?? Prefix(stage.Weights);
    private string Stack => config.AxialImage?.Stack ?? _root + (config.PatchImage?.Stack?.Path ?? "encoder.layer.");

    private VisionTransformer Bind(ModelWeights? weights) =>
        weights == null ? this : new(stage with { Weights = weights }, config, _root);

    private static string Prefix(ModelWeights weights)
    {
        foreach (var key in weights.Names)
        foreach (var marker in new[] { "embeddings.patch_embeddings.", "encoder.layer.", "layernorm.weight" })
        {
            int index = key.IndexOf(marker, StringComparison.Ordinal);
            if (index >= 0) return key[..index];
        }
        return "";
    }

    public PipelineReply Run()
    {
        int textLength = 0;
        Tensor x;
        if (config.PatchVideo != null) ValidateVideo(config.PatchVideo);
        if (config.PatchVideo is { Grid: { } rotary } video) return RunVideoGrid(video, rotary);
        int terminal = config.PatchImage is { } patch
            ? stage.OutputBlock(patch.Blocks, patch.Layers + (patch.FinalNorm ? 2 : 1))
            : config.NumHiddenLayers + 1;
        if (config.PatchImage is { } grid && (grid.ImageSize > stage.Limits.MaxImageSide ||
            grid.Height > stage.Limits.MaxImageSide || grid.Pixels > stage.Limits.MaxImagePixels ||
            grid.Width != config.HiddenSize || grid.Heads != config.NumAttentionHeads ||
            grid.Layers != config.NumHiddenLayers || grid.ImageSize != config.ImageSize || grid.Patch != config.PatchSize))
            throw new InvalidDataException("Invalid patch image stage.");
        if (config.PatchVideo is { Independent: true } sequence) return IndependentFrames(sequence);
        // Independent frames revisit the stack and shared relative biases span
        // multiple blocks. Those paths keep their original, reusable storage.
        bool sequential = stage.MultiBlockStage &&
            (config.PatchImage is { RelativeBias: false } || config.PatchVideo is { Independent: false });
        if (stage.First && config.PatchVideo != null)
        {
            using var stem = sequential ? _weights.Section(_root + "embeddings.") : null;
            x = Bind(stem).EmbedVideo(config.PatchVideo);
        }
        else if (stage.First && config.ModelType == "videomae") x = EmbedVideo(LegacyVideo());
        else if (stage.First)
        {
            var processor = new ImageProcessor(stage, config.ImageSettings);
            int target = config.ModelType == "dinov2" && processor.Settings.DoCenterCrop
                ? processor.Settings.CropDimension("width", config.ImageSize)
                : config.ImageSize;
            using var pixels = processor.Load(target, config.ModelType == "vilt", config.PatchImage?.Height);
            using var stem = sequential ? _weights.Section(_root + "embeddings.") : null;
            x = Bind(stem).Embed(pixels);
            if (config.ModelType == "vilt") x = JointText(x, out textLength);
        }
        else
        {
            using var input = new ActivationStream(stage, false);
            var frame = (config.PatchVideo?.Tokens ?? config.PatchImage?.Tokens) is { } tokens
                ? input.ReadBounded(ActivationLimit.Floats(3, tokens, config.HiddenSize), ActivationLimit.Integers())
                : input.Read(2);
            x = frame[0];
            textLength = frame[1].item<int>();
            input.ExpectEnd();
            if (x.ndim != 3 || x.size(0) != 1 || x.size(2) != config.HiddenSize || textLength < 0 ||
                textLength > config.MaxPositionEmbeddings || config.PatchVideo is { } clip &&
                (x.dtype != ScalarType.Float32 || x.size(1) != clip.Tokens || textLength != 0))
                throw new InvalidDataException("Invalid vision state.");
        }
        if (config.PatchImage is { } image && (textLength != 0 || x.dtype != ScalarType.Float32 ||
            !x.shape.AsSpan().SequenceEqual([1L, image.Tokens, image.Width])))
            throw new InvalidDataException("Invalid patch image activation.");
        x = EncodeLayers(x, sequential);
        if (!stage.Last)
        {
            using var output = new ActivationStream(stage, true);
            output.Write(x, tensor(textLength));
            return new(Format: "igpa");
        }
        if (stage.Task == "video-feature-extraction" && config.PatchVideo is { NoOutputNorm: true } ||
            stage.Task == "image-feature-extraction" && config.PatchImage is { FinalNorm: false })
            return FeatureMatrixOutput.Write(stage, x);
        if (!stage.Runs(terminal))
            throw new InvalidDataException("Incomplete image encoder.");
        string embeddings = _root + "embeddings.", stack = Stack;
        using var section = sequential ? _weights.Section(key => !key.StartsWith(stack, StringComparison.Ordinal) &&
            !key.StartsWith(embeddings, StringComparison.Ordinal)) : null;
        return Bind(section).Head(x, textLength);
    }

    private Tensor EncodeLayers(Tensor x, bool sequential = false)
    {
        for (int i = 0; i < config.NumHiddenLayers; i++)
        {
            if (!stage.Runs(i + 1)) continue;
            stage.Cancellation.ThrowIfCancellationRequested();
            using var section = sequential ? _weights.Section($"{Stack}{i}.") : null;
            var next = Bind(section).Block(x, i);
            x.Dispose();
            x = next;
        }
        return x;
    }

    internal Tensor Embed(Tensor pixels, long[]? stride = null, InterpolationMode? interpolation = null)
    {
        if (config.AxialImage is { Rotary: true } axial) return EmbedAxial(pixels, axial);
        using var scope = NewDisposeScope();
        string prefix = _root + "embeddings.";
        var kernel = _weights[prefix + "patch_embeddings.projection.weight"];
        var patch = nn.functional.conv2d(pixels, kernel, _weights.Optional(prefix + "patch_embeddings.projection.bias"),
            stride ?? [kernel.size(2), kernel.size(3)]);
        var tokens = patch.flatten(2).transpose(1, 2);
        var cls = _weights[prefix + "cls_token"];
        var extra = _weights.Optional(prefix + "distillation_token");
        if (config.PatchImage is { Absolute: false })
            return cat([cls, tokens], 1).MoveToOuterDisposeScope();
        var positions = _weights[prefix + "position_embeddings"];
        int special = extra is null ? 1 : 2;
        // The pretraining grid is explicit for learned image tables. Legacy exports
        // without these dimensions can still use an inferred square table.
        bool sameLength = positions.size(1) == tokens.size(1) + special;
        if (stride != null && !sameLength) throw new InvalidDataException("Mismatched spectrogram grid.");
        var training = config.AxialImage?.PositionTable;
        bool resize = training == null ? config.PatchImage == null && stride == null && patch.size(2) != patch.size(3)
            : training.Rows != patch.size(2) || training.Columns != patch.size(3);
        if (!sameLength || resize)
        {
            int rows = training?.Rows ?? (int)Math.Sqrt(positions.size(1) - special);
            int columns = training?.Columns ?? rows;
            if (rows <= 0 || columns <= 0 || rows * (long)columns != positions.size(1) - special)
                throw new InvalidDataException("Invalid image position grid.");
            var grid = positions.narrow(1, special, (long)rows * columns).transpose(1, 2)
                .reshape(1, config.HiddenSize, rows, columns);
            var resized = nn.functional.interpolate(grid, [patch.size(2), patch.size(3)],
                mode: interpolation ?? (config.ModelType == "dinov2" ? InterpolationMode.Bicubic : InterpolationMode.Bilinear),
                align_corners: config.ModelType == "vilt", antialias: config.InterpolateAntialias);
            positions = cat([positions.narrow(1, 0, special), resized.flatten(2).transpose(1, 2)], 1);
        }
        if (config.NumRegisterTokens > 0)
        {
            // Registers have no positional embedding. Place them between the positioned CLS and image patches.
            var registers = _weights[prefix + "register_tokens"];
            if (extra is not null || !registers.shape.AsSpan().SequenceEqual([1L, config.NumRegisterTokens, config.HiddenSize]))
                throw new InvalidDataException("Incompatible image register tokens.");
            tokens.add_(positions.narrow(1, 1, tokens.size(1)));
            return cat([cls + positions.narrow(1, 0, 1), registers, tokens], 1).MoveToOuterDisposeScope();
        }
        tokens = extra is null ? cat([cls, tokens], 1) : cat([cls, extra, tokens], 1);
        return tokens.add_(positions).MoveToOuterDisposeScope();
    }

    private Tensor JointText(Tensor pixels, out int length)
    {
        using var scope = NewDisposeScope();
        using var tokenizer = new CheckpointTokenizer(stage.Model, stage.Directory);
        var ids = tokenizer.Ids(stage.Text("question"), true);
        int limit = Math.Min(config.MaxPositionEmbeddings, stage.Limits.MaxQuestionTokens);
        if (ids.Length > limit)
        {
            long end = ids[^1];
            Array.Resize(ref ids, limit);
            ids[^1] = end;
        }
        length = ids.Length;
        const string prefix = "vilt.embeddings.text_embeddings.";
        var text = _weights.Lookup(prefix + "word_embeddings", ids);
        _weights.AddPositionsInPlace(text, prefix + "position_embeddings.weight");
        text.add_(_weights[prefix + "token_type_embeddings.weight"].select(0, 0));
        text = _weights.Norm(text, prefix + "LayerNorm", config.LayerNormEps).unsqueeze(0);
        var types = _weights["vilt.embeddings.token_type_embeddings.weight"];
        var joint = cat([text + types.select(0, 0), pixels + types.select(0, 1)], 1);
        return joint.MoveToOuterDisposeScope();
    }

    internal Tensor Block(Tensor x, int layer, AxialRotation? rotation = null)
    {
        using var scope = NewDisposeScope();
        var prefix = Stack + layer + ".";
        bool dino = config.ModelType == "dinov2" || config.AxialImage != null;
        int tile = stage.Limits.PrefillChunkTokens;
        int tokens = checked((int)x.size(1));
        int expansion = config.AxialImage?.Expansion ?? (config.PatchImage is { Stack: not null, RelativeBias: false } patch
            ? patch.Expansion : 0);
        var plan = expansion == 0 ? default : HeadGroupPlan.ForImage(tokens, config.HiddenSize,
            config.NumAttentionHeads, expansion, tile);
        int dense = FeedForwardRows(plan, tokens, config.HiddenSize, expansion, 11);
        var skip = config.PatchVideo is { Attention: PatchVideoAttention.Divided } clip
            ? DividedAttention(x, prefix, clip) : AttentionResidual(x, prefix, dino, rotation, plan);
        AddFeedForward(skip, rows => FeedForward(rows, prefix, dino), dense, plan.Count != 0);
        return skip.MoveToOuterDisposeScope();
    }

    private Tensor FeedForward(Tensor state, string prefix, bool dino)
    {
        var after = _weights.Norm(state, prefix + (dino ? "norm2" : "layernorm_after"), config.LayerNormEps);
        Tensor output;
        if (config.AxialImage is { } axial) output = AxialMlp(after, prefix + "mlp.", axial);
        else
        {
            var names = config.PatchImage?.Stack;
            var intermediate = Neural.Activate(_weights.Linear(after, prefix + (dino ? "mlp.fc1" : names?.Expand ?? "intermediate.dense")),
                config.HiddenAct);
            output = _weights.Linear(intermediate, prefix + (dino ? "mlp.fc2" : names?.Contract ?? "output.dense"));
        }
        if ((_weights.Optional(prefix + "layer_scale2.lambda1") ?? _weights.Optional(prefix + "lambda_2")) is { } scale2)
            output.mul_(scale2);
        return output;
    }

    internal PipelineReply RunSection()
    {
        if (config.AxialImage != null || config.PatchVideo is { Grid: not null } or { Attention: PatchVideoAttention.Spatial })
            throw new InvalidDataException("This patch geometry requires an intact attention block.");
        if (config.PatchVideo != null) ValidateVideo(config.PatchVideo);
        bool audio = config.ModelType == "audio-spectrogram-transformer";
        bool video = config.PatchVideo != null || config.ModelType == "videomae";
        bool divided = config.PatchVideo?.Attention == PatchVideoAttention.Divided;
        int side = config.ImageSize / config.PatchSize;
        bool paired = config.ModelType == "vilt";
        int positions = audio ? new SpectrogramGeometry(config.MaxLength, config.NumMelBins)
            .Positions(config.PatchSize, config.FrequencyStride, config.TimeStride)
            : video ? config.PatchVideo?.Tokens ?? checked(side * side * (config.NumFrames / config.LegacyTubeletFrames))
            : config.PatchImage?.Tokens ?? checked(paired ? 2 * side * side + 2 + config.MaxPositionEmbeddings : side * side + 2);
        int expansion = config.PatchImage?.Expansion ?? config.PatchVideo?.Expansion ?? config.IntermediateSize ??
            checked(config.HiddenSize * 4);
        return TensorSectionRunner.Run(stage, config.NumHiddenLayers, config.HiddenSize, positions,
            config.NumAttentionHeads, expansion, SectionProjection, Merge, [ActivationLimit.Integers()], Validate,
            pairedAttention: divided);

        Tensor Merge(Tensor x, Tensor update)
        {
            if (!divided || stage.Section is not { Attention: true } part || part.Second(true)) return update.add_(x);
            TemporalProjection(update, x, Stack + (stage.Start - 1) + ".", config.PatchVideo!, reduced: true);
            return x.alias();
        }

        void Validate(Tensor[] frame)
        {
            int value = frame[1].item<int>();
            if ((audio || video || config.PatchImage != null) && frame[0].size(1) != positions ||
                (audio ? value < 1 || value > config.MaxLength : value < 0 || value > (paired ? config.MaxPositionEmbeddings : 0)))
                throw new InvalidDataException("Invalid patch section metadata.");
        }
    }

    internal Tensor SectionProjection(Tensor x)
    {
        string prefix = Stack + (stage.Start - 1) + ".";
        bool dino = config.ModelType == AxialImageGeometry.Learned || config.AxialImage != null;
        var part = stage.Section!;
        if (!part.Attention) return FeedForward(x, prefix, dino);
        if (config.PatchVideo is { Attention: PatchVideoAttention.Divided } clip)
            return DividedAttention(x, prefix, clip, part);
        AxialRotation? rotation = config.AxialImage is { Rotary: true } grid
            ? new(grid.Channels / grid.Heads, grid.Theta, 1, grid.Rows, grid.Columns, x, normalizedCenters: true) : null;
        return AttentionResidual(x, prefix, dino, rotation, default, part.Count);
    }

    private int FeedForwardRows(HeadGroupPlan plan, int tokens, int width, int expansion, int copies)
    {
        int tile = stage.Limits.PrefillChunkTokens;
        if (plan.Count == 0) return tile;
        // A single native activation keeps the expanded input and output, plus
        // at most one copy for a quantized contraction. Composite and gated
        // activations retain the full feed-forward allowance.
        bool unary = config.AxialImage?.Gated != true && config.HiddenAct is "gelu" or "gelu_python"
            or "relu" or "silu" or "swish" or "tanh" or "sigmoid" or "linear" or "identity";
        return plan.DenseRows(tokens, width, expansion, tile, unary ? 3 : copies);
    }

    private void AddFeedForward(Tensor state, Func<Tensor, Tensor> project, int rowLimit, bool grouped)
    {
        // Only grouped attention adapts this tile to its released buffers. Keep
        // the original fixed row schedule for models without that optimization.
        var batches = new ProjectionBatches(checked((int)state.size(1)), rowLimit, balance: grouped);
        if (batches.Count == 1)
        {
            state.add_(project(state));
            return;
        }
        for (int i = 0; i < batches.Count; ++i)
        {
            stage.Cancellation.ThrowIfCancellationRequested();
            using var batch = NewDisposeScope();
            var (first, count) = batches[i];
            var rows = state.narrow(1, first, count);
            rows.add_(project(rows));
        }
    }

    private Tensor AttentionResidual(Tensor x, string prefix, bool dino, AxialRotation? rotation,
        HeadGroupPlan plan, int partialHeads = 0)
    {
        using var scope = NewDisposeScope();
        var before = _weights.Norm(x, prefix + (dino ? "norm1" : "layernorm_before"), config.LayerNormEps);
        string attention = prefix + "attention.";
        Tensor projection;
        if (plan.Count != 0)
        {
            var names = config.AxialImage?.Projections ?? config.PatchImage!.Stack!.Projections;
            var context = ProjectedHeads.Apply(_weights, before, attention + names.Query, attention + names.Key,
                attention + names.Value, config.NumAttentionHeads, plan, stage.Cancellation,
                config.AxialImage is { Rotary: true } model
                    ? (values, heads) => RotatePatches(values, model, rotation, heads, plan.QueryRows) : null);
            before.Dispose();
            int rows = plan.OutputRows(checked((int)x.size(1)), config.HiddenSize);
            projection = ProjectedHeads.Project(_weights, context, attention + names.Output, rows, stage.Cancellation);
        }
        else projection = config.AxialImage is { } axial
            ? AxialProjection(before, attention, axial, rotation, partialHeads)
            : ProjectAttention(before, attention, partialHeads);
        if ((_weights.Optional(prefix + "layer_scale1.lambda1") ?? _weights.Optional(prefix + "lambda_1")) is { } scale)
            projection.mul_(scale);
        return (partialHeads == 0 ? projection.add_(x) : projection).MoveToOuterDisposeScope();
    }

    private Tensor ProjectAttention(Tensor before, string prefix, int partialHeads = 0)
    {
        using var scope = NewDisposeScope();
        string attention = prefix + "attention.";
        var names = config.PatchImage?.Stack?.Projections ?? new ImageProjectionNames(ImageFeedForward.Dense, true);
        Tensor q, k, v;
        if (_weights.Has(attention + "qkv.weight"))
        {
            var packed = _weights.Linear(before, attention + "qkv").chunk(3, -1);
            (q, k, v) = (packed[0], packed[1], packed[2]);
        }
        else (q, k, v) = _weights.Triple(before, prefix + names.Query, prefix + names.Key, prefix + names.Value);
        if (_weights.Optional(attention + "q_bias") is { } queryBias) q.add_(queryBias);
        if (_weights.Optional(attention + "v_bias") is { } valueBias) v.add_(valueBias);
        var attended = config.PatchImage is { RelativeBias: true }
            ? RelativeImageAttention.Apply(stage, config, q, k, v, _root + "encoder.", attention)
            : partialHeads == 0 ? Attend(q, k, v) :
                Neural.AttentionRows(q, k, v, partialHeads, stage.Limits.PrefillChunkTokens, stage.Cancellation);
        return _weights.Linear(attended, prefix + names.Output).MoveToOuterDisposeScope();
    }

    private Tensor Attend(Tensor query, Tensor key, Tensor value) => Neural.AttentionRows(
        query, key, value, config.NumAttentionHeads, stage.Limits.PrefillChunkTokens, stage.Cancellation);

    private PipelineReply Head(Tensor x, int textLength)
    {
        if (_weights.Has(_root + "layernorm.weight")) x = _weights.Norm(x, _root + "layernorm", config.LayerNormEps);
        var cls = x.select(1, 0);
        if (stage.Task is "image-feature-extraction" or "video-feature-extraction")
        {
            // Independent frames are assembled into a nested result by the timeline.
            if (config.PatchVideo?.Independent == true)
                return PipelineReply.Data(Neural.Floats(x).Chunk(config.HiddenSize));
            return FeatureMatrixOutput.Write(stage, x);
        }
        if (stage.Task == "visual-question-answering")
        {
            var pooled = _weights.Linear(cls, "vilt.pooler.dense").tanh();
            var features = _weights.Norm(_weights.Linear(pooled, "classifier.0"), "classifier.1", 1e-5).gelu();
            var scores = _weights.Linear(features, "classifier.3").sigmoid().flatten();
            var label = checked((int)scores.argmax().item<long>());
            return PipelineReply.Data(new SelectedAnswer(config.Label(label), scores[label].item<float>()), textLength);
        }
        if (stage.Task is not ("image-classification" or "video-classification"))
            throw new NotSupportedException("Incompatible vision output.");
        if (_weights.Has("fc_norm.weight")) cls = _weights.Norm(x.mean([1]), "fc_norm", 1e-5);
        if (config.PatchImage is { Stack: null } && config.UseMeanPooling)
        {
            cls = x.narrow(1, 1, x.size(1) - 1).mean([1]);
            if (_weights.Has(_root + "pooler.layernorm.weight"))
                cls = _weights.Norm(cls, _root + "pooler.layernorm", config.LayerNormEps);
        }
        Tensor logits;
        if (_weights.Has("cls_classifier.weight"))
            logits = (_weights.Linear(cls, "cls_classifier") + _weights.Linear(x.select(1, 1), "distillation_classifier")) / 2;
        else
        {
            if (config.ModelType == "dinov2") cls = ClassVector(x, config.NumRegisterTokens + 1, true);
            logits = _weights.Linear(cls, "classifier");
        }
        var probabilities = Neural.Floats(logits.softmax(-1));
        return Classification.Rank(probabilities, config.Label, 5);
    }

    internal static Tensor ClassVector(Tensor x, int firstPatch, bool poolPatches)
    {
        var cls = x.select(1, 0);
        return poolPatches ? cat([cls, x.narrow(1, firstPatch, x.size(1) - firstPatch).mean([1])], -1) : cls;
    }
}
