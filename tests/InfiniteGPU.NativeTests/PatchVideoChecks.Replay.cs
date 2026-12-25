using System.Security.Cryptography;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Pipelines;
using InfiniteGPU.Pipelines.Runtime;
using InfiniteGPU.Pipelines.Vision;
using static TorchSharp.torch;

internal static partial class PatchVideoChecks
{
    // Keep the frame sampler, input activation and original weights fixed. Vary
    // a single property (stage cut, tile or thread count) between two replays.
    private static void ReplayVideoLayer(string[] args, CancellationToken ct)
    {
        if (args is not [var root, var ordinal, var layers, var chunk, var cpus, var destination, .. var compare] ||
            compare.Length > 1 || Directory.Exists(destination))
            throw new ArgumentException("Expected export stage layer_count tile threads new_directory [reference_directory].");
        int index = int.Parse(ordinal), take = int.Parse(layers), tile = int.Parse(chunk), threads = int.Parse(cpus);
        string work = Path.Combine(root, $"stage-{index}-0");
        string model = Path.Combine(root, $"weights-stage-{index}");
        var request = ReadRequest(work);
        var parameters = request.Parameters;
        var partition = parameters.Partition ?? throw new InvalidDataException("No video stages.");
        var plan = partition.Stages;
        var clip = Configuration.Read<VisionConfiguration>(model).PatchVideo ??
            throw new InvalidDataException("Missing video geometry.");
        if (index < 1 || index >= plan.Length - 1 || partition.Index != index || take < 1 || take > plan[index].Count ||
            plan[index].First + take > clip.Layers + 1 || threads < 1 || threads > Environment.ProcessorCount ||
            tile < 1 || clip.Grid == null)
            throw new ArgumentException("Expected an interior range of grid attention layers.");
        int remaining = plan[index].Count - take;
        plan[index] = plan[index] with { Count = take };
        var next = plan[index + 1];
        plan[index + 1] = next with { First = next.First - remaining, Count = next.Count + remaining };
        var limits = parameters.Pipeline.Limits! with { PrefillChunkTokens = tile };
        parameters = parameters with { Pipeline = parameters.Pipeline with { Limits = limits } };
        var target = Directory.CreateDirectory(destination);
        string input = Path.Combine(target.FullName, "input.activation");
        File.Copy(Path.Combine(work, "input.activation"), input);
        var reply = PipelineRunner.RunModel(target.FullName, model, parameters, limits, threads, ct);
        if (!reply.Ok || reply.Format != "igpa") throw new InvalidDataException("Invalid layer replay.");
        File.Move(Path.Combine(target.FullName, "result.bin"), input, true);
        using var result = File.OpenRead(input);
        Console.WriteLine($"Blocks [{plan[index].First},{plan[index + 1].First}), {tile} tile, {threads} threads, " +
            $"{reply.Seconds:F3}s, SHA256 {Convert.ToHexString(SHA256.HashData(result))}.");
        if (compare.Length == 0) return;
        using var scope = NewDisposeScope();
        using var weights = new ModelWeights(new SafeTensorArchive(model), ct);
        var errors = new ActivationError();
        errors.Add(Read(compare[0]), Read(target.FullName));
        errors.Verify(1e-4f);

        Tensor Read(string directory)
        {
            var receiver = parameters with { Partition = partition with { Index = index + 1 } };
            var stage = new StageContext(directory, model, weights, receiver, limits, ct);
            using var stream = new ActivationStream(stage, false);
            var data = stream.ReadBounded(ActivationLimit.Floats(3, clip.Tokens, clip.Width), ActivationLimit.Integers());
            stream.ExpectEnd();
            if (!data[0].shape.AsSpan().SequenceEqual([1L, clip.Tokens, clip.Width]) || data[1].item<int>() != 0)
                throw new InvalidDataException("Invalid replay activation.");
            return data[0];
        }
    }
}
