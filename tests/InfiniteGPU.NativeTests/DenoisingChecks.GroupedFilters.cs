using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;
using InfiniteGPU.Pipelines.Vision;
using static TorchSharp.torch;

internal static partial class DenoisingChecks
{
    private static void CompareGroupedFilters(CancellationToken ct)
    {
        using var random = new Generator(3922, CPU);
        var directory = Directory.CreateTempSubdirectory("InfiniteGPU-GroupedFilters-");
        try
        {
            // First tile ends in the middle of a group. Second case fits several
            // whole groups but must round down to a boundary before the last tile.
            Check(PipelineFamily.Whole, "custom.kernel", [518, 512, 3, 3], 2, true);
            Check(PipelineFamily.Whole, "custom.ohwi", [518, 512, 3, 3], 2, false, KernelLayout.OutputSpatialInput);
            Check(PipelineFamily.Residual, "mobile.blocks.1.conv_dw", [768, 256, 3, 3], 6, false);
            Check(PipelineFamily.Pyramid, "mit.stages.1.blocks.0.mlp.dwconv.dwconv", [1024, 1, 33, 33], 1024, true);
            Check(PipelineFamily.Detection, "model.input_projection", [1025, 1024, 1, 1], 1, true);
            Check(PipelineFamily.SpeechEncoder, "model.encoder.conv2", [512, 1024, 3], 1, true);
            Check(PipelineFamily.Vits, "duration_predictor.conv_dds.convs_dilated.0", [512, 512, 5], 2, false);
        }
        finally { directory.Delete(recursive: true); }
        Console.WriteLine("PASS grouped and depthwise filter tails, image graph, DETR, Whisper and VITS.");

        void Check(PipelineFamily family, string name, long[] shape, int groups, bool bias,
            KernelLayout layout = KernelLayout.OutputInputSpatial)
        {
            using var scope = NewDisposeScope();
            var kernel = randn(shape, generator: random).mul_(.02f).bfloat16();
            var stored = layout == KernelLayout.OutputSpatialInput ? kernel.permute(0, 2, 3, 1).contiguous() : kernel;
            var offset = bias ? randn([shape[0]], generator: random).bfloat16() : null;
            string key = name + ".weight";
            WeightSlice Weight(string label, Tensor value) => new(label, "", 0, value.numel() * 2, "BF16", value.shape);
            var slices = new List<WeightSlice> { Weight(key, stored) };
            if (offset is not null) slices.Add(Weight(name + ".bias", offset));
            using (var output = File.Create(Path.Combine(directory.FullName, "model.safetensors")))
            {
                output.Write(HubClient.CompactHeader(slices.ToArray()));
                output.Write(stored.bytes);
                if (offset is not null) output.Write(offset.bytes);
            }
            var archive = new SafeTensorArchive(directory.FullName);
            long threshold = kernel.numel() * sizeof(float);
            if (threshold <= PipelinePlanner.ConversionBufferBytes)
                throw new InvalidDataException("Expected a multi-tile filter.");
            using var weights = new ModelWeights(archive, ct, streamFromBytes: threshold, extendedStreaming: true)
            {
                ObserveRead = slice =>
                {
                    if (slice.Name == key) throw new InvalidOperationException("A filter was read in full.");
                }
            };
            var dense = kernel.to_type(ScalarType.Float32);
            var shift = offset?.to_type(ScalarType.Float32);
            long channels = groups * shape[1];
            Tensor expected, actual;
            if (family == PipelineFamily.Whole)
            {
                var input = randn([1, channels, 5, 6], generator: random);
                var graph = new ImageLayers(new((int)channels, 5, 6),
                    [new(ImageOperation.Convolution, name, new((int)shape[0], 3, 3),
                        Kernel: new(name, layout, bias), Groups: groups,
                        Size: new(3, 3), Stride: new(2, 2), Padding: new(2, 2), Dilation: new(2, 2))]);
                expected = nn.functional.conv2d(input, dense, shift, [2, 2], [2, 2], [2, 2], groups);
                actual = ImageLayerRunner.Evaluate(weights, input, graph, ct);
            }
            else
            {
                weights.UseFilters(family);
                using var section = weights.Section(name);
                if (shape.Length == 3)
                {
                    long stride = family == PipelineFamily.SpeechEncoder ? 2 : 1;
                    long dilation = family == PipelineFamily.Vits ? 3 : 1;
                    long pad = shape[2] / 2 * dilation;
                    var input = randn([2, channels, 7], generator: random);
                    expected = nn.functional.conv1d(input, dense, shift, stride, pad, dilation, groups);
                    actual = section.Convolve(input, name, [stride], [pad], [dilation], groups);
                }
                else if (family == PipelineFamily.Residual)
                {
                    var input = randn([2, channels, 5, 6], generator: random);
                    var padded = nn.functional.pad(input, new long[] { 1, 2, 1, 2 });
                    expected = nn.functional.conv2d(padded, dense, shift, [2, 2], [0, 0], [2, 2], groups);
                    actual = ImageConvolution.Apply(section, input, name, null, 2, 2, groups, ImagePadding.EndBiased);
                }
                else
                {
                    var input = randn([1, channels, shape[2], shape[3]], generator: random);
                    expected = nn.functional.conv2d(input, dense, shift, groups: groups);
                    actual = section.Convolve(input, name, [1, 1], [0, 0], groups: groups, hasBias: bias);
                }
            }
            if (!expected.shape.AsSpan().SequenceEqual(actual.shape) ||
                !((actual - expected).abs().max().item<float>() < 1e-4f))
                throw new InvalidDataException($"Streaming changed the {family} output.");
            try { _ = weights[key]; }
            catch (InvalidDataException) { return; }
            throw new InvalidDataException("A filter was retained.");
        }
    }
}
