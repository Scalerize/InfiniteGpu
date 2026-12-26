using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Diffusion;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

internal static partial class DenoisingChecks
{
    private static void CompareFilters(CancellationToken ct)
    {
        using var inference = inference_mode();
        using var random = new Generator(3921, CPU);
        var directory = Directory.CreateTempSubdirectory("InfiniteGPU-Filter-");
        try
        {
            foreach (var (type, format) in new[] { (ScalarType.Float32, "F32"), (ScalarType.Float16, "F16"),
                         (ScalarType.BFloat16, "BF16") })
            {
                using var scope = NewDisposeScope();
                WeightSlice Weight(string name, params long[] axes) => new(name, "", 0,
                    axes.Aggregate(type == ScalarType.Float32 ? 4L : 2L, (n, d) => n * d), format, axes);
                WeightSlice[] tensors =
                [
                    Weight("unet.conv_in.weight", 521, 256, 3, 3), Weight("unet.conv_in.bias", 521),
                    Weight("vae.decoder.time_conv_out.weight", 617, 256, 7, 1, 1),
                    Weight("visual.blocks.0.mlp.linear_fc1.weight", 401, 256),
                    Weight("visual.blocks.0.mlp.linear_fc1.bias", 401),
                    Weight("joiner.output_linear.weight", 511, 256), Weight("joiner.output_linear.bias", 511),
                    Weight("encoder.layers.1.self_attn.linear_k.weight", 64, 256),
                    Weight("encoder.layers.1.self_attn.linear_v.weight", 64, 256)
                ];
                using (var output = File.Create(Path.Combine(directory.FullName, "model.safetensors")))
                {
                    output.Write(HubClient.CompactHeader(tensors));
                    foreach (var t in tensors)
                    {
                        using var tile = NewDisposeScope();
                        output.Write(randn(t.Dimensions, generator: random).mul_(.03f).to_type(type).bytes);
                    }
                }

                var archive = new SafeTensorArchive(directory.FullName);
                using var legacy = new ModelWeights(archive, ct, streamFromBytes: ProjectionTiles.All);
                using var streamed = new ModelWeights(archive, ct, streamFromBytes: ProjectionTiles.All,
                    extendedStreaming: true);
                var image = randn([2, 256, 3, 5], generator: random);
                var expected = new DiffusionBlocks(legacy, 1, 1e-5, 1, ct).Conv(image, "unet.conv_in");
                Equal(expected, new DiffusionBlocks(streamed, 1, 1e-5, 1, ct).Conv(image, "unet.conv_in"));
                int groups = 0;
                Equal(expected, streamed.Filters("unet.conv_in", 30, (kernel, bias) =>
                {
                    ++groups;
                    var part = nn.functional.conv2d(image, kernel, bias, padding: [1, 1]);
                    if ((kernel.numel() + part.numel()) * sizeof(float) > PipelinePlanner.ConversionBufferBytes)
                        throw new InvalidDataException("Filter and temporary exceeded their shared tile.");
                    return part;
                }));
                if (groups != 2) throw new InvalidDataException("Expected two uneven filter groups.");
                // A zero-stride view simulates a very large video output without allocating it.
                const long plane = 1_300_000;
                _ = streamed.Filters("unet.conv_in", plane, (kernel, _) =>
                {
                    if (kernel.size(0) != 521) throw new InvalidDataException("An output channel exceeded the filter.");
                    Equal(legacy["unet.conv_in.weight"], kernel);
                    return zeros(1).expand(1, 521, plane);
                });
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
                using var interrupted = new ModelWeights(archive, stop.Token, streamFromBytes: ProjectionTiles.All,
                    extendedStreaming: true);
                try
                {
                    _ = interrupted.Filters("unet.conv_in", 30, (kernel, bias) =>
                    {
                        stop.Cancel();
                        return nn.functional.conv2d(image, kernel, bias, padding: [1, 1]);
                    });
                    throw new InvalidDataException("A cancelled filter ran to completion.");
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested && stop.IsCancellationRequested) { }

                var frames = randn([3, 256, 3, 4], generator: random);
                using var denseVae = legacy.Component("vae");
                using var tiledVae = streamed.Component("vae");
                Tensor Video(ModelWeights weights) => new DiffusionBlocks(weights, 1, 1e-5, 3, ct)
                    .TimeOutput(frames, "decoder.time_conv_out");
                Equal(Video(denseVae), Video(tiledVae));
                const string linear = "visual.blocks.0.mlp.linear_fc1";
                var input = randn([2, 7, 256], generator: random);
                Equal(legacy.Linear(input, linear), streamed.Linear(input, linear));
                const string joiner = "joiner.output_linear";
                Equal(legacy.Linear(input, joiner).narrow(-1, 53, 213), streamed.ProjectRows(input, joiner, 53, 213));
                const string key = "encoder.layers.1.self_attn.linear_k", value = "encoder.layers.1.self_attn.linear_v";
                using var mixed = new ModelWeights(archive, ct, streamFromBytes: 96 * 1024, extendedStreaming: true);
                var (keys, values) = mixed.Pair(input, key, value);
                Equal(legacy.Linear(input, key), keys);
                Equal(legacy.Linear(input, value), values);

                foreach (string name in new[] { "unet.conv_in.weight", linear + ".weight", joiner + ".weight" })
                {
                    try { _ = streamed[name]; }
                    catch (InvalidDataException) { continue; }
                    throw new InvalidDataException("A streamed tensor was retained.");
                }
            }
        }
        finally { directory.Delete(recursive: true); }
        Console.WriteLine("PASS F32/F16/BF16 filters, partial bias, vision and acoustic projections and fusion.");
        CompareGroupedFilters(ct);

        static void Equal(Tensor expected, Tensor actual)
        {
            if (!actual.shape.AsSpan().SequenceEqual(expected.shape) ||
                !((actual - expected).abs().max().item<float>() < 1e-4f))
                throw new InvalidDataException("Streaming changed the filter output.");
        }
    }
}
