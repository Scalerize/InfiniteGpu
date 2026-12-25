using System.Text.Json;

internal sealed partial class ImageClassificationFixture
{
    internal void Mobile(string path, bool poolFirst, bool classifier, bool mask = false)
    {
        void Norm2D(string name, int width)
        {
            Norm(name, width);
            Add(name + ".running_mean", width);
            Add(name + ".running_var", width);
        }
        void Gate(string name, int width)
        {
            Add(name + ".conv_reduce.weight", 3, width, 1, 1);
            Add(name + ".conv_reduce.bias", 3);
            Add(name + ".conv_expand.weight", width, 3, 1, 1);
            Add(name + ".conv_expand.bias", width);
        }
        Add("conv_stem.weight", 8, 3, 3, 3);
        Norm2D("bn1", 8);
        Add("blocks.0.0.conv.weight", 8, 8, 3, 3);
        Norm2D("blocks.0.0.bn1", 8);
        Add("blocks.1.0.conv_exp.weight", 12, 8, 3, 3);
        Norm2D("blocks.1.0.bn1", 12);
        Add("blocks.1.0.conv_pwl.weight", 8, 12, 1, 1);
        Norm2D("blocks.1.0.bn2", 8);
        Add("blocks.2.0.conv_dw.weight", 8, 1, 5, 5);
        Norm2D("blocks.2.0.bn1", 8);
        Gate("blocks.2.0.se", 8);
        Add("blocks.2.0.conv_pw.weight", 12, 8, 1, 1);
        Norm2D("blocks.2.0.bn2", 12);
        for (int i = 0; i < 2; i++)
        {
            string root = $"blocks.3.{i}.";
            Add(root + "conv_pw.weight", 24, 12, 1, 1);
            Norm2D(root + "bn1", 24);
            Add(root + "conv_dw.weight", 24, 1, 3, 3);
            Norm2D(root + "bn2", 24);
            Gate(root + "se", 24);
            Add(root + "conv_pwl.weight", 12, 24, 1, 1);
            Norm2D(root + "bn3", 12);
        }
        Add("conv_head.weight", 16, 12, 1, 1);
        if (poolFirst) Add("conv_head.bias", 16);
        else Norm2D("bn2", 16);
        if (classifier) Linear("classifier", 4, 16);
        if (mask)
        {
            void Project(string role, int input, int output)
            {
                string key = "segmentation_head." + role;
                Add(key + ".convolution.weight", output, input, 1, 1);
                Add(key + ".convolution.bias", output);
                Norm2D(key + ".normalization", output);
            }
            Project("conv_pool", 12, 3);
            Project("conv_aspp", 12, 5);
            Project("conv_projection", 8, 7);
            Add("segmentation_head.classifier.convolution.weight", 4, 7, 1, 1);
            Add("segmentation_head.classifier.convolution.bias", 4);
        }
        Save(path, JsonSerializer.Serialize(new
        {
            strides = new[] { 1, 2, 1, 2 }, activations = new[] { "relu6", "hard_swish", "silu", "relu" },
            hidden_act = poolFirst ? "hard_swish" : "silu", pool_first = poolFirst,
            same_padding = !poolFirst, hard_gate = poolFirst, batch_norm_eps = 1e-3, num_classes = classifier || mask ? 4 : 0,
            pretrained_cfg = new
            {
                input_size = new[] { 3, 15, 20 }, crop_mode = "squash", crop_pct = .85,
                mean = new[] { .45, .5, .55 }, std = new[] { .3, .2, .4 }
            }
        }));
    }
}
