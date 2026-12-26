using System.Runtime.InteropServices;
using System.Text.Json;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Pipelines;
using InfiniteGPU.Pipelines.Runtime;
using SkiaSharp;
using static TorchSharp.torch;

internal static class ImageLayerChecks
{
    internal static async Task RunAsync()
    {
        long baseline = Tensor.TotalCount;
        var root = Directory.CreateTempSubdirectory("image-layers-");
        try
        {
            foreach (var layout in Enum.GetValues<KernelLayout>())
                foreach (bool poolFirst in new[] { false, true })
                    await CheckAsync(root.CreateSubdirectory($"{layout}-{poolFirst}"), layout, poolFirst);
        }
        finally { root.Delete(true); }
        if (Tensor.TotalCount != baseline) throw new InvalidDataException("A layer retained native tensors.");
    }

    private static async Task CheckAsync(DirectoryInfo directory, KernelLayout layout, bool poolFirst)
    {
        var source = directory.CreateSubdirectory("source").FullName;
        const string pool = """{"type":"MaxPool2d","kernel_size":2}""";
        const string conv = """{"type":"Conv2d","name":"unknown","kernel_size":[1,1],"out_channels":2,"activation":"relu"}""";
        var config = $$"""
            {"model_type":"unrelated_name","input_shape":[3,4,4],"layers":[
              {{(poolFirst ? pool : conv)}},{{(poolFirst ? conv : pool)}},
              {"type":"AvgPool2D","kernel_size":1},{"type":"Add","source":2},
              {"type":"GlobalAveragePooling2D"},{"type":"Dense","name":"last"}
            ]}
            """;
        File.WriteAllText(Path.Combine(source, "config.json"), config);
        File.WriteAllText(Path.Combine(source, "preprocessor_config.json"), """
            {"do_resize":false,"do_normalize":false,"do_rescale":false}
            """);
        var weights = new List<WeightSlice>();
        using var buffer = new MemoryStream();
        Add("last.weight", [2, 2], [1, 2, -1, 1]);
        Add("last.bias", [2], [1, -3]);
        Add("unknown.bias", [2], [3, 0]);
        Add("unknown.weight", layout switch
        {
            KernelLayout.OutputInputSpatial => [2, 3, 1, 1],
            KernelLayout.OutputSpatialInput => [2, 1, 1, 3],
            _ => [1, 1, 3, 2]
        }, layout == KernelLayout.SpatialInputOutput ? [-1, 0, 0, 1, 0, 0] : [-1, 0, 0, 0, 1, 0]);
        using (var file = File.Create(Path.Combine(source, "model.safetensors")))
        {
            file.Write(HubClient.CompactHeader(weights));
            buffer.WriteTo(file);
        }
        using var hub = new HubClient(new RepositoryFixture(source));
        var policy = new HubReadPolicy();
        var bundle = await hub.MeasureAsync(await hub.InspectAsync(RepositoryFixture.Repository,
            RepositoryFixture.Revision, default), policy, default);
        var graph = bundle.Network!.ImageLayers;
        if (graph == null || graph.Layers[poolFirst ? 1 : 0].Kernel?.Layout != layout ||
            bundle.Network.UsesTokenizer(new(0, 1)) || !bundle.Supports("image-classification"))
            throw new InvalidDataException("Wrong image graph.");
        string model = directory.CreateSubdirectory("model").FullName;
        await hub.MaterializeAsync(bundle, new(0, 1), policy, model, default);
        using var bitmap = new SKBitmap(4, 4);
        for (int y = 0; y < 4; y++)
        for (int x = 0; x < 4; x++)
            bitmap.SetPixel(x, y, new SKColor((byte)(1 + 3 * (x % 2)), (byte)(y + 1), 0));
        using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        File.WriteAllBytes(Path.Combine(directory.FullName, "input.image"), png.ToArray());
        var limits = new PipelineRuntimeLimits();
        var job = new PipelineJob(bundle.Repository, bundle.Revision, "image-feature-extraction", 0,
            [], [], 1, PipelineBundle.Runtime, limits);
        var actual = PipelineRunner.RunModel(directory.FullName, model,
            new(job, new Dictionary<string, JsonElement>()), limits, 1, default).Json!.Value[0];
        var streamed = PipelineRunner.RunModel(directory.FullName, model,
            new(job with { ExtendedStreaming = true }, new Dictionary<string, JsonElement>())
                { StreamFromBytes = ProjectionTiles.All }, limits, 1, default).Json!.Value[0];
        if (streamed.GetRawText() != actual.GetRawText())
            throw new InvalidDataException($"Streaming changed the {layout} graph.");
        // Red has negative weight. Pooling first gives ReLU(3 - 4), pooling after gives ReLU(3 - 1).
        float red = poolFirst ? 0 : 4;
        if (Math.Abs(actual[0].GetSingle() - (red + 13)) > 1e-5 || Math.Abs(actual[1].GetSingle() - (3 - red)) > 1e-5)
            throw new InvalidDataException($"Layer order was not preserved: {actual}.");
        Console.WriteLine($"PASS {layout}, pool first = {poolFirst}, output {actual}.");

        void Add(string name, long[] shape, float[] values)
        {
            weights.Add(new(name, "", 0, values.Length * sizeof(float), "F32", shape));
            buffer.Write(MemoryMarshal.AsBytes(values.AsSpan()));
        }
    }
}
