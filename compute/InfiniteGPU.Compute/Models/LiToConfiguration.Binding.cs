namespace InfiniteGPU.Compute.Models;

public sealed partial record LiToConfiguration
{
    /// <summary>Bind the two perceiver stacks and the external sparse-structure decoder. The
    /// checkpoint's tensor roles determine the number of blocks and the feature widths.</summary>
    public static LiToConfiguration FromWeights(IEnumerable<WeightSlice> tensors, int numLatent) =>
        new Binding(tensors).Resolve(numLatent);

    public string VolumePrefix(int index, string root = Volume) => index < MiddleBlocks
        ? $"{root}middle_block.{index}" : $"{root}blocks.{index - MiddleBlocks}";

    private sealed class Binding
    {
        private readonly Dictionary<string, WeightSlice> _index = new(StringComparer.Ordinal);

        public Binding(IEnumerable<WeightSlice> tensors)
        {
            foreach (var t in tensors)
                if ((t.Name.StartsWith(Voxel, StringComparison.Ordinal) || t.Name.StartsWith(Point, StringComparison.Ordinal) ||
                     t.Name.StartsWith(Volume, StringComparison.Ordinal)) && !_index.TryAdd(t.Name, t))
                    throw Invalid();
        }

        public LiToConfiguration Resolve(int numLatent)
        {
            int residual = Count(Volume + "blocks.", ".conv1.weight");
            int expansion = Dimension(Point + "gs_output_shape_mlp.2.linear.weight") / 10;
            if (expansion == 0) throw Invalid();
            var config = new LiToConfiguration
            {
                NumLatent = numLatent,
                DimLatent = Dimension(Voxel + "input_linear.weight", 1),
                Resolution = Dimension(Voxel + "net.init_query"),
                VoxelWidth = Dimension(Voxel + "net.init_query", 3),
                VoxelChannels = Dimension(Voxel + "final_layer.linear.weight"),
                VoxelAttention = Dimension(VoxelStack + "0.ca_layer.linear_q.weight"),
                VoxelBlocks = Count(VoxelStack, ".ca_layer.linear_q.weight"),
                VoxelSelfLayers = Count(VoxelStack + "0.sa_layers.", ".linear_qkv.weight"),
                VoxelFrequencies = Dimension(Voxel + "net.zyx_pos_encoder.freq_bands"),
                MiddleBlocks = Count(Volume + "middle_block.", ".conv1.weight"),
                ResidualBlocks = residual,
                VolumeChannels = Channels(residual),
                PointWidth = Dimension(Point + "point_linear.weight"),
                PointBlocks = Count(PointStack, ".ca_layer.linear_q.weight"),
                PointSelfLayers = Count(PointStack + "0.sa_layers.", ".linear_qkv.weight"),
                PointFrequencies = Dimension(Point + "xyz_encoding.freq_bands"),
                Expansion = expansion,
                Harmonics = (Dimension(Point + "gs_output_color_mlp.2.linear.weight") / expansion - 1) / 3
            };
            config.Validate();
            int voxels = BindVoxels(config);
            BindVolume(config);
            var (points, heads) = BindPoints(config);
            if (_index.Count != 0) throw Invalid();
            return config with { VoxelMlpWidth = voxels, PointMlpWidth = points, HeadMlpWidth = heads };
        }

        private int[] Channels(int residual)
        {
            var channels = new List<int> { Dimension(Volume + "input_layer.weight") };
            for (int i = residual; _index.ContainsKey($"{Volume}blocks.{i}.conv.weight"); i += residual + 1)
            {
                int expanded = Dimension($"{Volume}blocks.{i}.conv.weight");
                if (expanded % 8 != 0) throw Invalid();
                channels.Add(expanded / 8);
            }
            return channels.ToArray();
        }

        private int BindVoxels(LiToConfiguration c)
        {
            Check(Voxel + "net.zyx_pos_encoder.freq_bands", c.VoxelFrequencies);
            Affine(Voxel + "input_linear", c.VoxelWidth, c.DimLatent);
            Check(Voxel + "net.init_query", c.Resolution, c.Resolution, c.Resolution, c.VoxelWidth);
            Affine(Voxel + "net.init_query_linear", c.VoxelWidth, checked(3 + 6 * c.VoxelFrequencies));
            int width = 0;
            for (int i = 0; i < c.VoxelBlocks; ++i)
                width = Math.Max(width, Perceiver($"{VoxelStack}{i}.", c.VoxelWidth, c.VoxelWidth,
                    c.VoxelAttention, c.VoxelSelfLayers, false));
            Affine(Voxel + "final_layer.norm_final", c.VoxelWidth);
            Affine(Voxel + "final_layer.linear", c.VoxelChannels, c.VoxelWidth);
            return width;
        }

        private void BindVolume(LiToConfiguration c)
        {
            Conv(Volume + "input_layer", c.VoxelChannels, c.VolumeChannels[0]);
            for (int i = 0; i < c.VolumeBlocks; ++i)
            {
                string prefix = c.VolumePrefix(i);
                var grid = c.Grid(i);
                if (grid.Upsample)
                {
                    Conv(prefix + ".conv", grid.InputChannels, checked(grid.OutputChannels * 8));
                    continue;
                }
                Affine(prefix + ".norm1", grid.InputChannels);
                Affine(prefix + ".norm2", grid.InputChannels);
                Conv(prefix + ".conv1", grid.InputChannels, grid.InputChannels);
                Conv(prefix + ".conv2", grid.InputChannels, grid.InputChannels);
            }
            Affine(Volume + "out_layer.0", c.VolumeChannels[^1]);
            Conv(Volume + "out_layer.2", c.VolumeChannels[^1], 1);
        }

        private (int Perceiver, int Heads) BindPoints(LiToConfiguration c)
        {
            Check(Point + "xyz_encoding.freq_bands", c.PointFrequencies);
            Affine(Point + "point_linear", c.PointWidth, checked(3 + 6 * c.PointFrequencies));
            int heads = Head(Point + "point_mlp", c.PointWidth);
            int width = 0;
            for (int i = 0; i < c.PointBlocks; ++i)
                width = Math.Max(width, Perceiver($"{PointStack}{i}.", c.PointWidth, c.DimLatent,
                    c.PointWidth, c.PointSelfLayers, true));
            heads = Math.Max(heads, Head(Point + "gs_output_shape_mlp", checked(c.Expansion * 10)));
            heads = Math.Max(heads, Head(Point + "gs_output_color_mlp", checked(c.Expansion * c.ColourWidth)));
            return (width, heads);

            int Head(string root, int outputWidth)
            {
                Affine(root + ".0", c.PointWidth);
                int hidden = Mlp(root + ".1", c.PointWidth, true);
                Affine(root + ".2.norm_final", c.PointWidth);
                Affine(root + ".2.linear", outputWidth, c.PointWidth);
                return hidden;
            }
        }

        private int Perceiver(string root, int width, int source, int attention, int repeats, bool gated)
        {
            if (gated) Affine(root + "kv_linear", source, source, false);
            Affine(root + "ca_ln", width);
            Affine(root + "ca_layer.layernorm_q", width);
            Affine(root + "ca_layer.layernorm_kv", source);
            Affine(root + "ca_layer.linear_q", attention, width);
            Affine(root + "ca_layer.linear_kv", checked(2 * attention), source);
            Affine(root + "ca_layer.linear_out", width, attention);
            Check(root + "ca_layer.rmsnorm_q.scale", attention);
            Check(root + "ca_layer.rmsnorm_k.scale", attention);
            int hidden = Mlp(root + "ca_mlp", width, gated);
            for (int layer = 0; layer < repeats; layer++)
            {
                Affine($"{root}ln1_layers.{layer}", width);
                Affine($"{root}ln2_layers.{layer}", width);
                var sa = $"{root}sa_layers.{layer}.";
                Affine(sa + "linear_qkv", checked(3 * attention), width);
                Affine(sa + "linear_out", width, attention);
                Check(sa + "rmsnorm_q.scale", attention);
                Check(sa + "rmsnorm_k.scale", attention);
                hidden = Math.Max(hidden, Mlp($"{root}mlp_layers.{layer}", width, gated));
            }
            return hidden;
        }

        private int Mlp(string root, int width, bool gated)
        {
            int hidden = Dimension(root + (gated ? ".w3.weight" : ".fc2.weight"), 1);
            Affine(root + (gated ? ".w12" : ".fc1"), gated ? checked(2 * hidden) : hidden, width, !gated);
            Affine(root + (gated ? ".w3" : ".fc2"), width, hidden, !gated);
            return hidden;
        }

        private void Affine(string name, int rows, int cols = 0, bool bias = true)
        {
            if (cols == 0) Check(name + ".weight", rows);
            else Check(name + ".weight", rows, cols);
            if (bias) Check(name + ".bias", rows);
        }

        private void Conv(string name, int from, int to)
        {
            Check(name + ".weight", to, from, 3, 3, 3);
            Check(name + ".bias", to);
        }

        private int Dimension(string name, int axis = 0)
        {
            if (!_index.TryGetValue(name, out var item) || item.Dimensions.Length <= axis ||
                item.Dimensions[axis] is <= 0 or > int.MaxValue) throw Invalid();
            return (int)item.Dimensions[axis];
        }

        private int Count(string root, string tail)
        {
            int n = 0;
            while (_index.ContainsKey($"{root}{n}{tail}")) n++;
            return n;
        }

        private void Check(string name, params long[] dimensions)
        {
            if (!_index.Remove(name, out var item)) throw Invalid();
            item.Validate(new TensorShape(name, dimensions));
        }

        private static InvalidDataException Invalid() => new(TensorProgram.Incomplete);
    }
}
