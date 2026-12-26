using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

public static partial class ProjectionTiles
{
    private static long FilterBytes(WeightSlice tensor)
    {
        long channels = tensor.Dimensions[0];
        if (channels is <= 0 or > int.MaxValue) return 0;
        long columns = 1;
        foreach (long size in tensor.Dimensions.AsSpan(1))
        {
            if (size <= 0 || size > int.MaxValue / sizeof(float) / columns) return 0;
            columns *= size;
        }
        return checked(channels * columns * sizeof(float));
    }

    /// <summary>Bind only kernels consumed by output-channel convolution in this architecture.
    /// A similarly named parameter in another graph may be transposed or indexed directly.</summary>
    public readonly struct Filters(PipelineFamily family, ImageLayers? graph = null,
        DepthwiseImageGeometry? depthwise = null, string? recurrentStem = null)
    {
        private readonly HashSet<string>? _declared = Declared(graph, depthwise);

        private static HashSet<string>? Declared(ImageLayers? graph, DepthwiseImageGeometry? depthwise)
        {
            if (depthwise != null)
            {
                var kernels = depthwise.Kernels;
                var names = new HashSet<string>(StringComparer.Ordinal)
                    { depthwise.Prefix + kernels.Stem + ".weight" };
                foreach (var layer in depthwise.Layers)
                    names.Add(layer.Prefix + (layer.Reduction ? "1" : kernels.Depthwise) + ".weight");
                return names;
            }
            if (graph == null) return null;
            var declared = new HashSet<string>(StringComparer.Ordinal);
            foreach (var layer in graph.Layers)
                if (layer.Operation == ImageOperation.Convolution &&
                    layer.Kernel is { Layout: KernelLayout.OutputInputSpatial or KernelLayout.OutputSpatialInput } kernel)
                    declared.Add(kernel.Module + ".weight");
            // A shared parameter must stay available if another layer needs a
            // strided output axis, irrespective of the order of the two uses.
            foreach (var layer in graph.Layers)
                if (layer.Kernel is { Layout: KernelLayout.SpatialInputOutput } kernel)
                    declared.Remove(kernel.Module + ".weight");
            return declared;
        }

        public long ResidentBytes(WeightSlice tensor)
        {
            if (tensor.DType is not ("F32" or "F16" or "BF16") ||
                !tensor.Name.EndsWith(".weight", StringComparison.Ordinal)) return 0;
            var path = tensor.Name.AsSpan()[..^7];
            bool enabled = (family, tensor.Dimensions.Length) switch
            {
                (PipelineFamily.Diffusion, 4 or 5) => Filter(tensor.Name),
                (PipelineFamily.Whole or PipelineFamily.Residual, 4) when _declared != null =>
                    _declared.Contains(tensor.Name),
                (PipelineFamily.Residual, 4) => Residual(path) ||
                    recurrentStem != null && path.SequenceEqual(recurrentStem),
                (PipelineFamily.Detection, 4) => path is "model.input_projection" ||
                    path.StartsWith(ResidualTopology.Backbone, StringComparison.Ordinal) && Backbone(path),
                (PipelineFamily.Pyramid, 4) => Pyramid(path),
                (PipelineFamily.SpeechEncoder, 3) => path is "encoder.conv1" or "encoder.conv2" ||
                    path.EndsWith(".encoder.conv1", StringComparison.Ordinal) ||
                    path.EndsWith(".encoder.conv2", StringComparison.Ordinal),
                (PipelineFamily.Vits, 3) => Vits(path),
                _ => false
            };
            return enabled ? FilterBytes(tensor) : 0;
        }

        private static bool Backbone(ReadOnlySpan<char> path) =>
            path[(path.LastIndexOf('.') + 1)..] is "conv1" or "conv2" or "conv3" ||
            path.EndsWith(".downsample.0", StringComparison.Ordinal);

        private static bool Residual(ReadOnlySpan<char> path)
        {
            // ContextMask separately indexes the global and local columns of conv_projection.
            if (path.StartsWith("mobile.mask.", StringComparison.Ordinal))
                return path is "mobile.mask.conv_pool.convolution" or "mobile.mask.conv_aspp.convolution" or
                    "mobile.mask.classifier.convolution";
            if (path.StartsWith("mobile.", StringComparison.Ordinal))
                return path[(path.LastIndexOf('.') + 1)..] is "conv" or "conv_pw" or "conv_dw" or "conv_exp" or
                    "conv_pwl" or "conv_reduce" or "conv_expand";
            return Backbone(path) || path.EndsWith(".convolution", StringComparison.Ordinal) &&
                (path.Contains("embedder.embedder.", StringComparison.Ordinal) ||
                 path.Contains("encoder.stages.", StringComparison.Ordinal));
        }

        private static bool Pyramid(ReadOnlySpan<char> path) =>
            path is "decode_head.linear_fuse" or "decode_head.classifier" ||
            path.EndsWith(".proj", StringComparison.Ordinal) && path.Contains("patch_embeddings.", StringComparison.Ordinal) ||
            path.EndsWith(".attention.self.sr", StringComparison.Ordinal) ||
            path.EndsWith(".attention.sequence_reduction.sequence_reduction", StringComparison.Ordinal) ||
            path.EndsWith(PyramidNames.Spatial, StringComparison.Ordinal);

        // Only folded OIW filters. The transposed upsampler and weight-normalized
        // pairs follow their original operators and retain their complete storage.
        private static bool Vits(ReadOnlySpan<char> path)
        {
            if (path is "text_encoder.project" or "decoder.conv_pre" or "decoder.conv_post" or "decoder.cond")
                return true;
            if (path.StartsWith("text_encoder.encoder.layers.", StringComparison.Ordinal))
                return path.EndsWith(".feed_forward.conv_1", StringComparison.Ordinal) ||
                    path.EndsWith(".feed_forward.conv_2", StringComparison.Ordinal);
            if (path.StartsWith("duration_predictor.", StringComparison.Ordinal))
                return path[(path.LastIndexOf('.') + 1)..] is "conv_pre" or "conv_proj" or "cond" or "conv_1" or "conv_2" or "proj" ||
                    path.Contains(".conv_dds.convs_dilated.", StringComparison.Ordinal) ||
                    path.Contains(".conv_dds.convs_pointwise.", StringComparison.Ordinal);
            if (path.StartsWith("flow.flows.", StringComparison.Ordinal))
                return path[(path.LastIndexOf('.') + 1)..] is "conv_pre" or "conv_post" or "cond_layer" ||
                    path.Contains(".wavenet.in_layers.", StringComparison.Ordinal) ||
                    path.Contains(".wavenet.res_skip_layers.", StringComparison.Ordinal);
            return path.StartsWith("decoder.resblocks.", StringComparison.Ordinal) &&
                (path.Contains(".convs1.", StringComparison.Ordinal) || path.Contains(".convs2.", StringComparison.Ordinal));
        }
    }
}
