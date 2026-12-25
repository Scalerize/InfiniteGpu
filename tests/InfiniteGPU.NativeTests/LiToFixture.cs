using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using static InfiniteGPU.Compute.Models.LiToConfiguration;
using static TorchSharp.torch;

/// <summary>A deterministic, tiny shape decoder with both MLP types, shifted windows and depth upsampling.</summary>
internal sealed class LiToFixture
{
    internal const int Tokens = 7;
    private const int Latent = 5, Voxels = 4, Channels = 3, Width = 16, Projected = 24;
    private readonly List<(WeightSlice Slice, Tensor Value)> _tensors = [];

    internal LiToFixture()
    {
        using var random = new Generator(79, CPU);
        void Add(string name, params long[] axes)
        {
            var value = randn(axes, generator: random).mul_(.1);
            if (axes.Length == 1 && !name.EndsWith(".bias", StringComparison.Ordinal)) value.add_(1);
            _tensors.Add((new(name, "", 0, value.numel() * 4, "F32", axes), value));
        }
        void Affine(string name, int rows, int cols = 0)
        {
            if (cols == 0) Add(name + ".weight", rows);
            else Add(name + ".weight", rows, cols);
            Add(name + ".bias", rows);
        }
        void Conv(string name, int output, int input)
        {
            Add(name + ".weight", output, input, 3, 3, 3);
            Add(name + ".bias", output);
        }
        void Mlp(string root, bool gated)
        {
            if (gated)
            {
                Add(root + ".w12.weight", 2 * Width, Width);
                Add(root + ".w3.weight", Width, Width);
            }
            else
            {
                Affine(root + ".fc1", 2 * Width, Width);
                Affine(root + ".fc2", Width, 2 * Width);
            }
        }
        void Stack(string name, bool points)
        {
            int context = points ? Latent : Width;
            int embed = points ? Width : Projected;
            for (int i = 0; i < 2; ++i)
            {
                string layer = $"{name}{i}.";
                if (points) Add(layer + "kv_linear.weight", Latent, Latent);
                Affine(layer + "ca_ln", Width);
                Affine(layer + "ca_layer.layernorm_q", Width);
                Affine(layer + "ca_layer.layernorm_kv", context);
                Affine(layer + "ca_layer.linear_q", embed, Width);
                Affine(layer + "ca_layer.linear_kv", 2 * embed, context);
                Affine(layer + "ca_layer.linear_out", Width, embed);
                Add(layer + "ca_layer.rmsnorm_q.scale", embed);
                Add(layer + "ca_layer.rmsnorm_k.scale", embed);
                Mlp(layer + "ca_mlp", points);
                for (int j = 0; j < 2; ++j)
                {
                    Affine($"{layer}ln1_layers.{j}", Width);
                    Affine($"{layer}ln2_layers.{j}", Width);
                    Affine($"{layer}sa_layers.{j}.linear_qkv", 3 * embed, Width);
                    Affine($"{layer}sa_layers.{j}.linear_out", Width, embed);
                    Add($"{layer}sa_layers.{j}.rmsnorm_q.scale", embed);
                    Add($"{layer}sa_layers.{j}.rmsnorm_k.scale", embed);
                    Mlp($"{layer}mlp_layers.{j}", points);
                }
            }
        }
        void Head(string name, int width)
        {
            Affine(name + ".0", Width);
            Mlp(name + ".1", true);
            Affine(name + ".2.norm_final", Width);
            Affine(name + ".2.linear", width, Width);
        }

        Add(Voxel + "net.init_query", Voxels, Voxels, Voxels, Width);
        Add(Voxel + "net.zyx_pos_encoder.freq_bands", 4);
        Affine(Voxel + "net.init_query_linear", Width, 27);
        Affine(Voxel + "input_linear", Width, Latent);
        Stack(VoxelStack, false);
        Affine(Voxel + "final_layer.norm_final", Width);
        Affine(Voxel + "final_layer.linear", Channels, Width);
        Conv(Volume + "input_layer", Width, Channels);
        foreach (var (layer, width) in new[] { ("middle_block.0", Width), ("blocks.0", Width), ("blocks.2", 8) })
        {
            for (int k = 1; k <= 2; ++k)
            {
                Affine($"{Volume}{layer}.norm{k}", width);
                Conv($"{Volume}{layer}.conv{k}", width, width);
            }
        }
        Conv(Volume + "blocks.1.conv", 8 * 8, Width);
        Affine(Volume + "out_layer.0", 8);
        Conv(Volume + "out_layer.2", 1, 8);
        Add(Point + "xyz_encoding.freq_bands", 3);
        Affine(Point + "point_linear", Width, 21);
        Head(Point + "point_mlp", Width);
        Stack(PointStack, true);
        Head(Point + "gs_output_shape_mlp", 30);
        Head(Point + "gs_output_color_mlp", 39);
    }

    internal WeightSlice[] Weights => _tensors.Select(t => t.Slice).ToArray();
    internal void Write(string directory, LiToConfiguration? config = null, int start = 0, int end = int.MaxValue)
    {
        var items = _tensors.Where(t =>
        {
            if (config is null) return true;
            int block = config.BlockOf(t.Slice.Name);
            return block >= start && block < end;
        }).ToArray();
        using var file = File.Create(Path.Combine(directory, "model.safetensors"));
        file.Write(HubClient.CompactHeader(items.Select(p => p.Slice).ToList()));
        foreach (var tensor in items) file.Write(tensor.Value.bytes);
    }
}
