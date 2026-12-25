using InfiniteGPU.Compute.Planning;

internal sealed partial class ImageClassificationFixture
{
    internal void PatchVideo(string path, PatchVideoAttention mode, bool sinusoidal = false, bool mean = false, bool classifier = true)
    {
        const string prefix = "camera.";
        bool tubelets = mode == PatchVideoAttention.Tubelets;
        string stem = prefix + "embeddings.";
        if (!sinusoidal) Add(stem + "cls_token", 1, 1, 8);
        if (sinusoidal) Add(stem + "patch_embeddings.projection.weight", 8, 3, 3, 2, 2);
        else if (tubelets)
        {
            // Non-square patches and a trailing incomplete tubelet exercise floor division.
            Add(stem + "patch_embeddings.projection.weight", 8, 3, 3, 2, 4);
            Add(stem + "position_embeddings", 1, 17, 8);
        }
        else
        {
            Add(stem + "patch_embeddings.projection.weight", 8, 3, 4, 4);
            Add(stem + "position_embeddings", 1, 5, 8);
            if (mode != PatchVideoAttention.Spatial) Add(stem + "time_embeddings", 1, 27, 8);
        }
        Add(stem + "patch_embeddings.projection.bias", 8);
        for (int i = 0; i < 2; ++i)
        {
            string layer = $"{prefix}encoder.layer.{i}.";
            Norm(layer + "layernorm_before", 8);
            Norm(layer + "layernorm_after", 8);
            if (sinusoidal)
            {
                Add(layer + "attention.attention.query.weight", 8, 8);
                Add(layer + "attention.attention.key.weight", 8, 8);
                Add(layer + "attention.attention.value.weight", 8, 8);
                Add(layer + "attention.attention.q_bias", 8);
                Add(layer + "attention.attention.v_bias", 8);
            }
            else if (tubelets)
            {
                Linear(layer + "attention.attention.query", 8, 8);
                Add(layer + "attention.attention.key.weight", 8, 8);
                Linear(layer + "attention.attention.value", 8, 8);
            }
            else Linear(layer + "attention.attention.qkv", 24, 8);
            Linear(layer + "attention.output.dense", 8, 8);
            if (mode == PatchVideoAttention.Divided)
            {
                Norm(layer + "temporal_layernorm", 8);
                Linear(layer + "temporal_attention.attention.qkv", 24, 8);
                Linear(layer + "temporal_attention.output.dense", 8, 8);
                Linear(layer + "temporal_dense", 8, 8);
            }
            Linear(layer + "intermediate.dense", 17, 8);
            Linear(layer + "output.dense", 8, 17);
        }
        Norm(mean ? "fc_norm" : prefix + "layernorm", 8);
        if (classifier && mode != PatchVideoAttention.Joint) Linear("classifier", 3, 8);
        Save(path, mode switch
        {
            PatchVideoAttention.Tubelets when sinusoidal => """{"model_type":"custom","num_frames":7,"image_size":8,"num_attention_heads":2,"tubelet_size":3}""",
            PatchVideoAttention.Tubelets => """{"model_type":"custom","num_frames":7,"image_size":8,"num_attention_heads":2,"tubelet_size":[3,2,4]}""",
            PatchVideoAttention.Spatial => """{"num_frames":27,"image_size":8,"num_attention_heads":2,"attention_type":"space_only"}""",
            PatchVideoAttention.Divided => """{"num_frames":27,"image_size":8,"num_attention_heads":2,"attention_type":"divided_space_time"}""",
            _ => """{"num_frames":27,"image_size":8,"num_attention_heads":2,"attention_type":"joint_space_time"}"""
        });
        File.WriteAllText(Path.Combine(path, "preprocessor_config.json"),
            """{"rescale_factor":0.00784313725490196,"do_rescale":true,"offset":true,"do_normalize":false}""");
    }
}
