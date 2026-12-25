using InfiniteGPU.Compute.Models;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Geometry;

/// <summary>One mean-flow step. Each stage owns a contiguous subset of the input projection,
/// joint attention layers and velocity head. The image is never needed again after projection.</summary>
internal sealed class FlowGenerator(StageContext stage, FlowConfiguration config, bool sequential = false)
{
    private readonly string _prefix = config.Prefix;

    internal Tensor? Run(int firstBlock, Tensor? condition)
    {
        stage.Cancellation.ThrowIfCancellationRequested();
        config.Validate();
        int output = checked(firstBlock + config.BlockCount) - 1;
        int patches = config.Patches;
        int tokens = config.Tokens;
        if (stage.End <= firstBlock || stage.Start > output || stage.Limits.PrefillChunkTokens < 1)
            throw new InvalidDataException("Invalid flow partition.");

        using var scope = NewDisposeScope();
        Tensor state;
        long seed;
        if (stage.Runs(firstBlock))
        {
            condition ??= ReadCondition();
            RequireShape(condition, config.ConditionTokens, config.DimCondition);
            seed = stage.Limits.DiffusionSeed ?? Random.Shared.NextInt64();
            using var noise = Noise(seed);
            using var section = sequential ? stage.Weights.Section(name => config.BlockOf(name) == 0) : null;
            var input = section == null ? stage : stage with { Weights = section };
            state = new FlowEmbedding(input, config, _prefix).Project(condition, noise, tokens);
            condition.Dispose();
        }
        else
        {
            if (condition is not null) throw new InvalidDataException("Unexpected flow conditioning.");
            using var input = new ActivationStream(stage, false);
            var pair = input.Read(2);
            input.ExpectEnd();
            state = pair[0];
            RequireShape(state, stage.Start == output ? patches : tokens, config.HiddenSize);
            if (pair[1].dtype != ScalarType.Int64 || pair[1].shape.Length != 0)
                throw new InvalidDataException("Invalid flow seed.");
            seed = pair[1].item<long>();
            if (stage.Limits.DiffusionSeed is { } expected && seed != expected)
                throw new InvalidDataException("The flow seed changed between stages.");
        }

        int begin = Math.Max(firstBlock + 1, stage.Start);
        int end = Math.Min(output, stage.End);
        if (begin < end)
        {
            var layers = new FlowTransformer(stage, config, _prefix);
            layers.Apply(state, begin - firstBlock - 1, end - firstBlock - 1, sequential);
            // After the last joint layer neither image nor timestep rows affect the velocity.
            if (end == output) state = state.narrow(1, 0, patches);
        }
        if (!stage.Runs(output))
        {
            using var stream = new ActivationStream(stage, true);
            stream.Write(state, tensor(seed));
            return null;
        }

        var latents = Decode(state, seed);
        if (stage.Runs(output + 1)) return latents.MoveToOuterDisposeScope();
        using var target = new ActivationStream(stage, true);
        target.Write(latents);
        return null;
    }

    private Tensor ReadCondition()
    {
        using var input = new ActivationStream(stage, false);
        var condition = input.Read(1)[0];
        input.ExpectEnd();
        return condition;
    }

    // Reconstruct the same initial value at both ends, sending only the CPU generator seed.
    private Tensor Noise(long seed)
    {
        using var random = new Generator(unchecked((ulong)seed), CPU);
        return randn(1, config.NumLatent, config.DimLatent, generator: random);
    }

    private Tensor Decode(Tensor state, long seed)
    {
        using var scope = NewDisposeScope();
        string head = _prefix + "modality_final_layers.0.";
        using var section = sequential ? stage.Weights.Component(head[..^1], sequential: true) : null;
        var weights = section ?? stage.Weights;
        if (section != null) head = "";
        var scale = weights[head + "norm.scale"];
        var result = Noise(seed);
        // The inverse patch mapping is a strided view. Updating the destination in place
        // avoids a full normalized sequence and a second copy of the reordered velocity.
        var target = result.view(1, config.PatchSize, config.Patches, config.DimLatent).transpose(1, 2);
        for (int first = 0; first < config.Patches;)
        {
            stage.Cancellation.ThrowIfCancellationRequested();
            using var batch = NewDisposeScope();
            int rows = Math.Min(stage.Limits.PrefillChunkTokens, config.Patches - first);
            var hidden = FlowTransformer.Normalize(state.narrow(1, first, rows), scale);
            var velocity = weights.Linear(hidden, head + "linear");
            RequireShape(velocity, rows, checked(config.PatchSize * config.DimLatent));
            target.narrow(1, first, rows).add_(velocity.view(1, rows, config.PatchSize, config.DimLatent)
                .mul_(1.0 - config.TimeEpsilon));
            first += rows;
        }
        return result.mul_(config.LatentStd).add_(config.LatentMean).MoveToOuterDisposeScope();
    }

    private static void RequireShape(Tensor tensor, int length, int channels)
    {
        if (tensor.dtype != ScalarType.Float32 || !tensor.shape.AsSpan().SequenceEqual([1L, length, channels]))
            throw new InvalidDataException("Invalid flow activation dimensions.");
    }

}
