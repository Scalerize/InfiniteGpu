using System.Runtime.InteropServices;
using System.Text.Json;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Vision;

internal sealed partial class VisionTransformer
{
    // Older pinned jobs contain only the original video description. Derive their
    // per-tubelet layout from the same kernel without retaining the whole input clip.
    private PatchVideoGeometry LegacyVideo()
    {
        var kernel = _weights[_root + "embeddings.patch_embeddings.projection.weight"];
        var clip = new PatchVideoGeometry(_root, PatchVideoAttention.Tubelets, config.ImageSize, config.NumFrames,
            checked((int)kernel.size(2)), checked((int)kernel.size(3)), checked((int)kernel.size(4)),
            config.HiddenSize, config.HiddenSize, config.NumAttentionHeads, config.NumHiddenLayers, 0, Sinusoidal: true);
        ValidateVideo(clip);
        return clip;
    }

    private void ValidateVideo(PatchVideoGeometry clip)
    {
        clip.Validate();
        stage.OutputBlock(clip.Blocks, clip.Features().Blocks);
        if (clip.Root != _root || clip.Width != config.HiddenSize || clip.Heads != config.NumAttentionHeads ||
            clip.Layers != config.NumHiddenLayers || clip.NumFrames != config.NumFrames || clip.ImageSize != config.ImageSize ||
            clip.NumFrames > stage.Limits.MaxVideoFrames || clip.ImageSize > stage.Limits.MaxImageSide ||
            (long)clip.ImageSize * clip.ImageSize > stage.Limits.MaxImagePixels)
            throw new InvalidDataException("Incompatible video geometry or server limits.");
    }

    private PipelineReply IndependentFrames(PatchVideoGeometry clip)
    {
        using var output = stage.Last ? null : new ActivationStream(stage, true);
        var frames = stage.Last ? new JsonElement[clip.NumFrames] : null;
        VideoInput.VisitIntervals(stage, clip.NumFrames, clip.ImageSize, FrameSampling.Uniform, stage.Last,
            ActivationLimit.Floats(3, clip.Tokens, clip.Width),
            (input, first, count) =>
            {
                if (input.dtype != ScalarType.Float32 || !(stage.First
                    ? input.shape.AsSpan().SequenceEqual([1L, 3, clip.ImageSize, clip.ImageSize])
                    : input.shape.AsSpan().SequenceEqual([1L, clip.Tokens, clip.Width])))
                    throw new InvalidDataException("Invalid independent video frame.");
                var state = EncodeLayers(stage.First ? Embed(input) : input);
                if (output != null) output.Write(state, tensor(new[] { first, count }));
                else
                {
                    // This layout returns one prediction per frame. It has no temporal pooling operation.
                    var result = Head(state, 0).Json ?? throw new InvalidDataException("Missing video slice.");
                    Array.Fill(frames!, result, first, count);
                }
            });
        return frames == null ? new(Format: "igpa") : PipelineReply.Data(frames);
    }

    private Tensor EmbedVideo(PatchVideoGeometry clip)
    {
        using var scope = NewDisposeScope();
        string stem = _root + "embeddings.";
        string projection = stem + (clip.Grid == null ? "patch_embeddings.projection" : "patch_embeddings.proj");
        var kernel = _weights[projection + ".weight"];
        var bias = _weights.Optional(projection + ".bias");
        var position = clip.PrefixTokens == 0 ? null : _weights[stem + "position_embeddings"];
        var state = empty(1, clip.Tokens, clip.Width, ScalarType.Float32);
        if (position is not null)
            state.narrow(1, 0, 1).copy_(_weights[stem + "cls_token"]).add_(position.narrow(1, 0, 1));
        if (clip.Attention == PatchVideoAttention.Tubelets)
        {
            // Non-overlapping tubelets can be convolved as soon as the last frame in their depth arrives.
            var group = empty(clip.Depth, 3, clip.ImageSize, clip.ImageSize, ScalarType.Float32);
            var steps = clip.Sinusoidal ? new double[(clip.Width + 1) / 2] : [];
            for (int i = 0; i < steps.Length; i++) steps[i] = Math.Pow(10000, 2d * i / clip.Width);
            VideoInput.Visit(stage, clip.NumFrames, clip.ImageSize, FrameSampling.Uniform, (image, first, count) =>
            {
                RequireShape(image);
                for (int time = first; time < first + count; ++time)
                {
                    stage.Cancellation.ThrowIfCancellationRequested();
                    using var step = NewDisposeScope();
                    int slot = time % clip.Depth;
                    group.narrow(0, slot, 1).copy_(image);
                    if (slot + 1 != clip.Depth) continue;
                    var patches = nn.functional.conv3d(group.transpose(0, 1).unsqueeze(0), kernel, bias,
                        [clip.Depth, clip.PatchHeight, clip.PatchWidth]);
                    int start = clip.PrefixTokens + time / clip.Depth * clip.Patches;
                    var target = state.narrow(1, start, clip.Patches);
                    target.copy_(patches.flatten(2).transpose(1, 2));
                    if (clip.Sinusoidal) AddPositions(target, start, clip.Width, steps);
                    else if (position is not null) target.add_(position.narrow(1, start, clip.Patches));
                }
            });
        }
        else
        {
            var temporal = _weights[stem + "time_embeddings"];
            var spatial = position!.narrow(1, 1, clip.Patches);
            var tokens = state.narrow(1, 1, clip.Tokens - 1).view(clip.Patches, clip.NumFrames, clip.Width);
            VideoInput.Visit(stage, clip.NumFrames, clip.ImageSize, FrameSampling.Uniform, (image, first, count) =>
            {
                RequireShape(image);
                var patches = nn.functional.conv2d(image, kernel, bias, [clip.PatchHeight, clip.PatchWidth]);
                var frame = patches.flatten(2).transpose(1, 2).add_(spatial).transpose(0, 1);
                // Only time positions differ when several sampled frames refer to the same image.
                tokens.narrow(1, first, count).copy_(frame).add_(temporal.narrow(1, first, count));
            });
        }
        return state.MoveToOuterDisposeScope();

        void RequireShape(Tensor image)
        {
            if (image.size(2) != clip.ImageSize || image.size(3) != clip.ImageSize)
                throw new InvalidDataException("The processed frame does not match the video patch grid.");
        }
    }

    private static void AddPositions(Tensor tokens, int first, int width, ReadOnlySpan<double> steps)
    {
        var values = MemoryMarshal.Cast<byte, float>(tokens.bytes);
        for (int offset = 0; offset < values.Length; offset += width)
        {
            int position = first + offset / width;
            for (int i = 0; i < width; i += 2)
            {
                var (sin, cos) = Math.SinCos(position / steps[i / 2]);
                values[offset + i] += (float)sin;
                if (i + 1 < width) values[offset + i + 1] += (float)cos;
            }
        }
    }

    private Tensor DividedAttention(Tensor state, string layer, PatchVideoGeometry clip, TensorSection? section = null)
    {
        using var scope = NewDisposeScope();
        var target = section == null ? state.alias() : zeros_like(state);
        if (section == null || !section.Second(true))
            TemporalProjection(state, target, layer, clip, section?.Count ?? 0);
        if (section == null || section.Second(true))
            SpatialProjection(state, target, layer, clip, section?.Count ?? 0);
        return target.MoveToOuterDisposeScope();
    }

    private static Tensor PatchRows(Tensor state, PatchVideoGeometry clip) =>
        state.narrow(1, 1, clip.Tokens - 1).view(clip.Patches, clip.NumFrames, clip.Width);

    private void TemporalProjection(Tensor source, Tensor target, string layer, PatchVideoGeometry clip,
        int partialHeads = 0, bool reduced = false)
    {
        using var scope = NewDisposeScope();
        var tokens = PatchRows(source, clip);
        var output = PatchRows(target, clip);
        int batch = Math.Max(1, stage.Limits.PrefillChunkTokens / clip.NumFrames);
        for (int patch = 0; patch < clip.Patches;)
        {
            stage.Cancellation.ThrowIfCancellationRequested();
            using var step = NewDisposeScope();
            int length = Math.Min(batch, clip.Patches - patch);
            var window = tokens.narrow(0, patch, length);
            var delta = output.narrow(0, patch, length);
            var attended = reduced ? window : ProjectAttention(
                _weights.Norm(window, layer + "temporal_layernorm", config.LayerNormEps),
                layer + "temporal_attention.", partialHeads);
            if (partialHeads == 0) delta.add_(_weights.Linear(attended, layer + "temporal_dense"));
            else delta.copy_(attended);
            patch += length;
        }
    }

    private void SpatialProjection(Tensor source, Tensor target, string layer, PatchVideoGeometry clip, int partialHeads)
    {
        using var scope = NewDisposeScope();
        var tokens = PatchRows(source, clip);
        var output = PatchRows(target, clip);
        // Every frame sees the same class token. Only the projected deltas are averaged.
        var cls = source.narrow(1, 0, 1);
        var update = zeros_like(cls);
        for (int time = 0; time < clip.NumFrames; ++time)
        {
            stage.Cancellation.ThrowIfCancellationRequested();
            using var step = NewDisposeScope();
            var frame = tokens.select(1, time).unsqueeze(0);
            var input = _weights.Norm(cat([cls, frame], 1), layer + "layernorm_before", config.LayerNormEps);
            var delta = ProjectAttention(input, layer + "attention.", partialHeads);
            output.select(1, time).unsqueeze(0).add_(delta.narrow(1, 1, clip.Patches));
            update.add_(delta.narrow(1, 0, 1));
        }
        target.narrow(1, 0, 1).add_(update.div_(clip.NumFrames));
    }
}
