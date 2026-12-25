using InfiniteGPU.Compute.Models;

internal sealed partial class ImageClassificationFixture
{
    internal void Pyramid(string directory, bool grouped, bool segmentation, bool classification)
    {
        var names = new PyramidNames("camera.", grouped);
        int previous = 3;
        for (int level = 0; level < 2; ++level)
        {
            int width = 8 + level * 4;
            string patch = names.Patch(level);
            Add(patch + ".proj.weight", width, previous, 3, 3);
            Norm(patch + ".layer_norm", width);
            Norm(names.Norm(level), width);
            for (int i = 0; i <= level; i++)
            {
                string block = names.Layer(level) + i;
                Norm(block + names.FirstNorm, width);
                Norm(block + names.SecondNorm, width);
                foreach (string name in new[] { names.Query, names.Key, names.Value, names.Output })
                    Linear(block + name, width, width);
                if (level == 0)
                {
                    Add(block + names.Shrink + ".weight", width, width, 2, 2);
                    Norm(block + names.ShrinkNorm, width);
                }
                Linear(block + names.Expand, 2 * width, width);
                Add(block + PyramidNames.Spatial + ".weight", 2 * width, 1, 3, 3);
                Linear(block + names.Reduce, width, 2 * width);
            }
            if (segmentation) Linear(names.Projection(level), 6, width);
            previous = width;
        }
        if (segmentation)
        {
            Add("decode_head.linear_fuse.weight", 6, 12, 1, 1);
            Norm("decode_head.batch_norm", 6);
            Add("decode_head.batch_norm.running_mean", 6);
            Add("decode_head.batch_norm.running_var", 6);
            Add("decode_head.classifier.weight", 4, 6, 1, 1);
            Add("decode_head.classifier.bias", 4);
        }
        if (classification) Linear("classifier", 3, previous);
        Save(directory, """{"num_attention_heads":[2,3],"strides":[2,2],"hidden_act":"gelu"}""");
        File.WriteAllText(Path.Combine(directory, "preprocessor_config.json"), """{"size":{"height":13,"width":19}}""");
    }
}
