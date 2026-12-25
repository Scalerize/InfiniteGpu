using System.Text.Json;
using System.Text.Json.Nodes;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;

internal static partial class AxialImageChecks
{
    private static async Task PackedImagesAsync(DirectoryInfo work, string image, CancellationToken ct)
    {
        foreach (var (poolFirst, classifier, mask) in new[]
                 {
                     (false, false, false), (false, true, false), (true, false, false), (true, true, false),
                     (false, false, true)
                 })
        {
            var path = work.CreateSubdirectory($"mobile-{poolFirst}-{classifier}-{mask}");
            string folder = path.CreateSubdirectory("source").FullName;
            new ImageClassificationFixture().Mobile(folder, poolFirst, classifier, mask);
            var description = JsonNode.Parse(File.ReadAllBytes(Path.Combine(folder, "config.json")))!.AsObject();
            var raw = new SafeTensorArchive(folder).Tensors.ToArray();
            if (poolFirst && classifier) await TransposedStorageAsync(path, folder, raw, ct);
            if (mask)
            {
                foreach (string role in new[] { "conv_projection.normalization.bias", "conv_aspp.convolution.weight",
                             "classifier.convolution.weight" })
                    Reject(() => TensorSchema.Bind(JsonSerializer.SerializeToElement(description),
                        raw.Where(t => t.Name != "segmentation_head." + role).ToArray()));
                var invalid = description.DeepClone().AsObject();
                invalid["num_labels"] = 5;
                Reject(() => TensorSchema.Bind(JsonSerializer.SerializeToElement(invalid), raw));
            }
            foreach (string field in new[] { "strides", "activations", "hidden_act" })
            {
                var altered = description.DeepClone().AsObject();
                altered.Remove(field);
                Reject(() => TensorSchema.Bind(JsonSerializer.SerializeToElement(altered), raw));
            }
            foreach (string name in new[] { "blocks.2.0.se.conv_expand.weight", "blocks.3.1.bn2.running_var" })
                Reject(() => TensorSchema.Bind(JsonSerializer.SerializeToElement(description), raw.Where(t => t.Name != name).ToArray()));
            await VerifyAsync(path, folder, image, ct, stream: true);
            if (mask || classifier)
                await VerifyFeatureRoute(path.CreateSubdirectory("features"), folder, image, true, ct);
        }
        foreach (var (windows, distilled, continuous) in new[]
                 {
                     (false, false, false), (false, true, false), (true, false, false), (true, false, true)
                 })
        {
            var path = work.CreateSubdirectory($"packed-{windows}-{distilled}-{continuous}");
            string folder = path.CreateSubdirectory("source").FullName;
            new ImageClassificationFixture().PackedImage(folder, windows, distilled, continuous);
            var description = JsonNode.Parse(File.ReadAllBytes(Path.Combine(folder, "config.json")))!.AsObject();
            var config = JsonSerializer.SerializeToElement(description);
            var raw = new SafeTensorArchive(folder).Tensors.ToArray();
            var model = TensorSchema.Bind(config, raw).Network;
            Require(model.ImageLayout == (windows ? ImageWeightLayout.Window : ImageWeightLayout.Patch), "Wrong packed tower.");
            var index = model.StageIndex(raw);
            Require(ReferenceEquals(index, model.StageIndex(index)), "Repeated canonicalization changed the index.");
            Require(index.All(t => !t.Name.EndsWith("relative_position_index", StringComparison.Ordinal)),
                "Unused window indices were copied.");
            string stem = windows ? "encoder.layers.0.blocks.0.attention.self." : "encoder.layer.0.attention.attention.";
            if (continuous)
            {
                Require(model.Windows?.Image?.Pretrained is [{ Height: 4, Width: 4 }, { Height: 2, Width: 2 }] &&
                    model.Windows.Window == 3 && !index.Any(t => t.Name.EndsWith("relative_coords_table", StringComparison.Ordinal)),
                    "The continuous position scales were not derived from the training and inference windows.");
                foreach (string name in new[] { "q_bias", "v_bias", "cpb_mlp.0.weight", "logit_scale" })
                    Reject(() => TensorSchema.Bind(config, raw.Where(t => !t.Name.EndsWith(".attn." + name, StringComparison.Ordinal)).ToArray()));
                RejectChange(d => d.Remove("architecture"));
                RejectChange(d => d["architecture"] = "custom_window4to0_8to10");
                var args = description.DeepClone().AsObject();
                args.Remove("architecture");
                args["model_args"]!["window_size"] = 3;
                args["model_args"]!["pretrained_window_sizes"] = new JsonArray(4, 2);
                var explicitModel = TensorSchema.Bind(JsonSerializer.SerializeToElement(args), raw).Network;
                Require(explicitModel.Windows?.Image?.Pretrained is [{ Height: 4, Width: 4 }, { Height: 2, Width: 2 }],
                    "The explicit training dimensions were ignored.");
            }
            foreach (string parameter in continuous ? new[] { "weight" } : new[] { "weight", "bias" })
            {
                var joint = raw.First(t => t.Name.EndsWith(".attn.qkv." + parameter, StringComparison.Ordinal));
                int i = 0;
                foreach (string role in new[] { "query", "key", "value" })
                {
                    var item = index.Single(t => t.Name == stem + role + "." + parameter);
                    Require(item.Length * 3 == joint.Length && item.Offset == joint.Offset + i * item.Length &&
                        item.File == joint.File && item.Dimensions[0] == 8,
                        "The packed projection did not preserve its range.");
                    ++i;
                }
                Reject(() => TensorSchema.Bind(config, raw.Select(t => t == joint ? t with { Length = t.Length - 1 } : t).ToArray()));
                Reject(() => TensorSchema.Bind(config, [.. raw, joint with { Name = joint.Name["timm_model.".Length..] }]));
            }
            void RejectChange(Action<JsonObject> change)
            {
                var altered = description.DeepClone().AsObject();
                change(altered);
                Reject(() => TensorSchema.Bind(JsonSerializer.SerializeToElement(altered), raw));
            }
            RejectChange(d => d["global_pool"] = "concat");
            RejectChange(d => d["num_classes"] = "3");
            RejectChange(d => d["pretrained_cfg"]!["std"] = new JsonArray(.5, 0, .5));
            RejectChange(d => d["pretrained_cfg"]!["crop_pct"] = -1);
            if (!windows)
            {
                RejectChange(d => d.Remove("model_args"));
                RejectChange(d => d["num_heads"] = 4);
                RejectChange(d => d["model_args"]!["head_dim"] = 3);
            }
            await VerifyAsync(path, folder, image, ct, stream: true);
            await VerifyFeatureRoute(path.CreateSubdirectory("features"), folder, image, true, ct);
        }
    }
}
