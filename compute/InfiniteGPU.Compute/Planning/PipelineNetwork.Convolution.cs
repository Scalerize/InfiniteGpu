using System.Text.Json;

namespace InfiniteGPU.Compute.Planning;

public sealed partial record PipelineNetwork
{
    private static PipelineNetwork Convolutional(JsonElement root, string model)
    {
        if (model == "resnet")
        {
            if (root.TryGetProperty("residual_image", out _)) return ResidualImageGeometry.Read(root);
            int depth = root.GetProperty("depths").GetArrayLength();
            if (depth < 1 || root.GetProperty("hidden_sizes").GetArrayLength() != depth)
                throw new InvalidDataException("Invalid ResNet stages.");
            int embedding = root.TryGetProperty("embedding_size", out var c) ? c.GetInt32() : 64;
            return new(PipelineFamily.Residual, depth, embedding, root.GetProperty("hidden_sizes")[0].GetInt32(),
                1, 224 * 224, VisualLayers: depth);
        }
        int encoder = root.GetProperty("encoder_layers").GetInt32();
        int decoder = root.GetProperty("decoder_layers").GetInt32();
        if (encoder < 1 || decoder < 1) throw new InvalidDataException("Invalid DETR layers.");
        return new(PipelineFamily.Detection, checked(encoder + decoder),
            root.GetProperty("d_model").GetInt32(), root.GetProperty("encoder_ffn_dim").GetInt32(),
            root.GetProperty("encoder_attention_heads").GetInt32(), 800 * 1333, EncoderLayers: encoder);
    }

    private PipelineNetwork DetectBackbone(IEnumerable<string> names)
    {
        int groups = ResidualTopology.GroupCount(names);
        return this with { VisualLayers = groups, Layers = checked(Layers - VisualLayers + groups) };
    }

    internal PipelineNetwork WithResolution(JsonElement config)
    {
        if (ImageLayout != null) return this;
        if (!config.TryGetProperty("size", out var size)) return this;
        int Dimension(string field, int fallback) => size.ValueKind switch
        {
            JsonValueKind.Number => size.GetInt32(),
            JsonValueKind.Object when size.TryGetProperty(field, out var value) => value.GetInt32(),
            _ => fallback
        };
        bool detection = Family == PipelineFamily.Detection;
        int shortEdge = Dimension("shortest_edge", Dimension("width", detection ? 800 : 224));
        int longEdge = detection ? Dimension("longest_edge", checked((int)Math.Round(shortEdge * 1333d / 800))) :
            Dimension("height", shortEdge);
        if (shortEdge <= 0 || longEdge <= 0) throw new InvalidDataException("Invalid preprocessing size.");
        return this with
        {
            Positions = checked(shortEdge * longEdge),
            DepthwiseImage = DepthwiseImage is null ? null : DepthwiseImage with { Width = shortEdge, Height = longEdge },
            ResidualImage = ResidualImage is null ? null : ResidualImage with { Width = shortEdge, Height = longEdge },
            Pyramid = Pyramid is null ? null : Pyramid with { Width = shortEdge, Height = longEdge }
        };
    }

    private int ConvolutionBlock(string name)
    {
        if (name.EndsWith(".num_batches_tracked", StringComparison.Ordinal)) return Unused;
        if (Family == PipelineFamily.Residual)
        {
            if (name.Contains("embedder.", StringComparison.Ordinal)) return 0;
            if (Layer(name, "encoder.stages.") is int stage) return checked(stage + 1);
            return Blocks - 1;
        }
        const string backbone = "model.backbone.conv_encoder.model.";
        if (name.StartsWith(backbone, StringComparison.Ordinal))
            return Layer(name, backbone + "layer") ?? 0;
        if (name.StartsWith("model.input_projection.", StringComparison.Ordinal)) return VisualLayers + 1;
        if (Layer(name, "model.encoder.layers.") is int layer) return checked(VisualLayers + 1 + layer);
        if (name == "model.query_position_embeddings.weight") return VisualLayers + 1 + EncoderLayers;
        if (Layer(name, "model.decoder.layers.") is int query) return checked(VisualLayers + 1 + EncoderLayers + query);
        return Blocks - 1;
    }

    internal long[] ConvolutionWorkspace(long binaryBytes)
    {
        if (ResidualImage != null) return ResidualImage.Workspace(binaryBytes);
        if (Mobile != null) return Mobile.Workspace(binaryBytes);
        checked
        {
            var result = new long[Blocks];
            long stem = Family == PipelineFamily.Residual ? Width : 64;
            long channels = Family == PipelineFamily.Residual ? Expansion : 256;
            long pixels = Positions;
            // Each residual group halves both spatial axes and usually doubles its channels.
            result[0] = binaryBytes + sizeof(float) * pixels * (16 + stem);
            long feature = (pixels + 15) / 16 * channels;
            for (int i = 1; i <= VisualLayers; i++)
            {
                result[i] = sizeof(float) * feature * 6;
                feature = (feature + 1) / 2;
            }
            if (Family == PipelineFamily.Detection)
            {
                long tokens = (pixels + 1023) / 1024;
                for (int i = VisualLayers + 1; i < result.Length; i++)
                    result[i] = sizeof(float) * tokens * (16L * Width + 2L * Expansion);
                result[VisualLayers + 1] += sizeof(float) * 2L * feature;
            }
            else result[^1] = sizeof(float) * 4L * feature;
            return result;
        }
    }
}
