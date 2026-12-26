using System.Diagnostics;
using System.Text.Json;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Diffusion;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

internal static partial class DenoisingChecks
{
    private static void CompareSlabs(string root, CancellationToken ct)
    {
        string work = Path.Combine(root, "stage-4-0");
        string model = Path.Combine(root, "weights-stage-4");
        var request = JsonSerializer.Deserialize<PipelineRequest>(File.ReadAllBytes(Path.Combine(work, "request.json")),
            JsonSerializerOptions.Web) ?? throw new InvalidDataException("Missing request.");
        if (request.Parameters.Partition?.Stages.Length != 5)
            throw new InvalidDataException("Expected a complete decoder from a five-stage recording.");
        using var scope = NewDisposeScope();
        using var inference = inference_mode();
        using var weights = new ModelWeights(new SafeTensorArchive(model), ct);
        var stage = new StageContext(work, model, weights, request.Parameters, request.Parameters.Pipeline.Limits!, ct);
        using var input = new ActivationStream(stage, false);
        var latent = input.Read(1)[0];
        input.ExpectEnd();
        var config = Configuration.Read<WanAutoencoderConfig>(model, "vae.config.json");
        CompareSlabs(weights, latent, config, ct, [256, 32, 7, 3]);
    }

    private static void CompareSlabs(ModelWeights root, Tensor latent, WanAutoencoderConfig config, CancellationToken ct,
        int[] tiles, ModelWeights? streamed = null)
    {
        using var scope = NewDisposeScope();
        using var weights = root.Component("vae");
        using var filtered = streamed?.Component("vae");
        var reference = Run(weights, int.MaxValue);
        foreach (int tile in tiles)
        {
            using var batch = NewDisposeScope();
            var actual = Run(filtered ?? weights, tile);
            var difference = (actual - reference).abs();
            float maximum = difference.max().item<float>();
            double rms = Math.Sqrt(difference.square().mean().item<float>());
            long colors = (Raster(reference) != Raster(actual)).sum().item<long>();
            Console.WriteLine($"  tile={tile} maximum={maximum:E5}, RMS={rms:E5}, changed channels={colors}.");
            if (!actual.shape.AsSpan().SequenceEqual(reference.shape) || !(maximum <= 5e-4f) || !(rms <= 2e-5))
                throw new InvalidDataException($"The bounded convolution changed the decoded volume for tile {tile}.");
        }

        static Tensor Raster(Tensor x) => ((x + 1) * 127.5).clamp(0, 255).round().to_type(ScalarType.Byte);

        Tensor Run(ModelWeights source, int tile)
        {
            using var pass = NewDisposeScope();
            long start = Stopwatch.GetTimestamp();
            var decoder = new WanAutoencoder(source, config, ct, tile);
            var state = latent.alias();
            for (int i = 0; i < config.DimMult.Length + 2; ++i)
            {
                var next = decoder.DecodeBlock(state, i);
                state.Dispose();
                state = next;
            }
            if (tiles.Length > 3)
                Console.WriteLine($"  decoder tile={tile} {Stopwatch.GetElapsedTime(start).TotalSeconds:F3}s.");
            return state.MoveToOuterDisposeScope();
        }
    }

    private static void CheckVolumes(string checkpoint, CancellationToken ct)
    {
        using var scope = NewDisposeScope();
        using var inference = inference_mode();
        if (VolumeSlab.ConditioningTile(32, 48, 16, 24, 3) != 32 ||
            VolumeSlab.ConditioningTile(128, 256, 96, 512, 3) != 3 ||
            VolumeSlab.ConditioningTile(32, 48, 3, 1536, 3) != 3)
            throw new InvalidDataException("A video conditioning frame exceeded its scratch budget.");
        using var random = new Generator(291, CPU);
        var archive = new SafeTensorArchive(checkpoint);
        using var weights = new ModelWeights(archive, ct);
        using var streamed = new ModelWeights(archive, ct, streamFromBytes: ProjectionTiles.All, extendedStreaming: true);
        var config = Configuration.Read<WanAutoencoderConfig>(Path.Combine(checkpoint, "vae"));
        foreach (int frames in new[] { 1, 3 })
        {
            var latent = randn([1, 3, frames, 5, 7], generator: random);
            CompareSlabs(weights, latent, config, ct, [5, 2, 1], streamed);
        }
    }
}
