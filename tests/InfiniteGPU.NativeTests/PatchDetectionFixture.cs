internal sealed partial class ImageClassificationFixture
{
    internal void Detector(string directory, string? positions)
    {
        const string prefix = "camera.";
        const string stem = prefix + "embeddings.";
        Add(stem + "cls_token", 1, 1, 8);
        Add(stem + "detection_tokens", 1, 3, 8);
        Add(stem + "position_embeddings", 1, 19, 8);
        Add(stem + "patch_embeddings.projection.weight", 8, 3, 2, 2);
        Add(stem + "patch_embeddings.projection.bias", 8);
        if (positions != null) Add(prefix + "encoder." + positions, 2, 1, 19, 8);
        for (int i = 0; i < 3; ++i)
        {
            string layer = $"{prefix}encoder.layer.{i}.";
            Norm(layer + "layernorm_before", 8);
            Norm(layer + "layernorm_after", 8);
            string attention = layer + "attention.attention.";
            Linear(attention + "query", 8, 8);
            Linear(attention + "key", 8, 8);
            Linear(attention + "value", 8, 8);
            Linear(layer + "attention.output.dense", 8, 8);
            Linear(layer + "intermediate.dense", 17, 8);
            Linear(layer + "output.dense", 8, 17);
        }
        Norm(prefix + "layernorm", 8);
        Linear("class_labels_classifier.layers.0", 11, 8);
        Linear("class_labels_classifier.layers.1", 5, 11);
        Linear("bbox_predictor.layers.0", 13, 8);
        Linear("bbox_predictor.layers.1", 9, 13);
        Linear("bbox_predictor.layers.2", 4, 9);
        Save(directory, """{"image_size":[6,10],"num_attention_heads":2,"layer_norm_eps":1e-6}""");
    }
}
