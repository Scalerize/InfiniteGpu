using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Contracts.Models;

internal static partial class DenoisingChecks
{
    private static WeightSlice AliasMatrix(string name, int rows = 12, int columns = 12) =>
        new(name + ".weight", "fixture", 0, rows * columns * sizeof(float), "F32", [rows, columns]);

    private static WeightSlice[] AliasPair(string name, int rows = 12, int columns = 12) =>
    [
        AliasMatrix(LowRankProjection.Store(name + ".lora_down"), 3, columns),
        AliasMatrix(LowRankProjection.Store(name + ".lora_up"), rows, 3)
    ];

    private static void DualStreamAliases(PipelineAdapter choice)
    {
        const string role = "transformer.", dual = "transformer_blocks.0.attn.";
        const string single = "single_transformer_blocks.11.", context = "context_embedder.token_refiner.refiner_blocks.0.";
        var modules = new List<WeightSlice>();
        foreach (string axis in new[] { "q", "k", "v" })
        {
            modules.Add(AliasMatrix(role + dual + "to_" + axis));
            modules.Add(AliasMatrix(role + dual + "add_" + axis + "_proj"));
            modules.Add(AliasMatrix(role + context + "attn.to_" + axis));
            modules.Add(AliasMatrix(role + single + "attn.to_" + axis));
        }
        modules.Add(AliasMatrix(role + single + "proj_mlp", 48));
        modules.Add(AliasMatrix(role + "norm_out.linear", 24));
        WeightSlice[] aliases =
        [
            .. AliasPair("lora_unet_double_blocks_0_img_attn_qkv", 36),
            .. AliasPair("lora_unet_double_blocks_0_txt_attn_qkv", 36),
            .. AliasPair("lora_transformer_txt_in_individual_token_refiner_blocks_0_self_attn_qkv", 36),
            .. AliasPair("lora_transformer_single_blocks_11_linear1", 84),
            .. AliasPair("lora_unet_final_layer_adaLN_modulation_1", 24)
        ];
        var mapped = LowRankProjection.Bind([.. modules, .. aliases], choice);
        if (mapped.Count != 14 || mapped[single + "proj_mlp"] is not { First: 36, Output: 48 } ||
            mapped[dual + "add_k_proj"].First != 12 || mapped[context + "attn.to_v"].First != 24 ||
            !mapped["norm_out.linear"].Swap)
            throw new InvalidDataException("Flattening changed an attention partition or affine order.");
        foreach (WeightSlice[] invalid in new WeightSlice[][]
        {
            [.. modules, .. aliases, .. AliasPair("model.diffusion_model.single_blocks.11.linear1", 84)],
            [.. modules, .. AliasPair("lora_unet_single_blocks_1_linear1", 84)],
            [.. modules, .. AliasPair("lora_unet_single_blocks_11_linear1", 83)],
            [.. modules, .. aliases, AliasMatrix(role + "double_blocks_0_img_attn_qkv", 36)],
            [.. modules.Where(t => t.Name != role + single + "attn.to_k.weight"), .. aliases]
        }) RejectAliases(invalid, choice);
    }

    private static void RejectAliases(WeightSlice[] invalid, PipelineAdapter choice)
    {
        try { LowRankProjection.Bind(invalid, choice); }
        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException) { return; }
        throw new InvalidDataException("Ambiguous, overlapping or incomplete expert adapter accepted.");
    }

    private static void ExpertAliases()
    {
        const string query = "blocks.0.attn1.to_q", key = "blocks.0.attn2.to_k";
        const string high = "transformer.", low = "transformer_2.";
        var choice = new PipelineAdapter(VideoSelection, "choices/a.safetensors", "baked", .75);
        DualStreamAliases(choice);
        WeightSlice[] layers = [AliasMatrix(high + query, 12, 12), AliasMatrix(high + key, 12, 12),
            AliasMatrix(low + query, 12, 12), AliasMatrix(low + key, 12, 12)];
        WeightSlice[] adapted = [.. layers, .. AliasPair(high + "lora_unet_blocks_0_self_attn_q"),
            .. AliasPair(low + "model.diffusion_model.blocks.0.cross_attn.k")];
        if (LowRankProjection.Bind(adapted, choice).Keys.Single() != query ||
            LowRankProjection.Bind(adapted, choice, role: "transformer_2").Keys.Single() != key)
            throw new InvalidDataException("A video projection leaked across denoiser roles.");
        const string joined = "transformer_blocks.0.attn.", refiner = "token_refiner.refiner_blocks.0.attn.";
        WeightSlice[] windows =
        [
            AliasMatrix(high + joined + "qkv_proj", 36, 12), AliasMatrix(high + refiner + "qkv_proj", 36, 12),
            AliasMatrix(high + joined + "to_out.0", 12, 12), AliasMatrix(high + refiner + "to_out.0", 12, 12),
            .. AliasPair(joined + "to_q"), .. AliasPair(joined + "to_v")
        ];
        var pairs = LowRankProjection.Bind(windows, choice);
        if (pairs.Count != 2 || pairs[joined + "to_q"].TargetFirst != 0 ||
            pairs[joined + "to_v"] is not { TargetFirst: 24, TargetRows: 36, Output: 12 })
            throw new InvalidDataException("A sparse adapter folded a gap in its joined attention target.");
        WeightSlice[] flattened =
        [
            .. windows[..4], .. AliasPair("lora_unet_transformer_blocks_0_attn_to_k"),
            .. AliasPair("lora_transformer_token_refiner_blocks_0_attn_qkv_proj", 36),
            AliasMatrix(high + "transformer_blocks.0.ff.net.0.proj", 24), .. AliasPair("lora_unet_blocks_0_mlp_fc1", 24)
        ];
        var views = LowRankProjection.Bind(flattened, choice);
        if (views.Count != 3 || views[joined + "to_k"].TargetFirst != 12 ||
            views[refiner + "qkv_proj"].Output != 36 || views["transformer_blocks.0.ff.net.0.proj"].Swap)
            throw new InvalidDataException("A flattened projection changed the order of its physical rows.");
        WeightSlice[] combined = [AliasMatrix(high + "proj_in", 12, 12), AliasMatrix(high + "audio_proj_in", 12, 12),
            .. AliasPair("model.diffusion_model.patchify_proj"), .. AliasPair("lora_unet_audio_patchify_proj"),
            AliasMatrix(high + "transformer_blocks.0.attn1.to_q", 12, 12),
            AliasMatrix(high + "transformer_blocks.0.audio_attn1.to_q", 12, 12)];
        if (!LowRankProjection.Bind(combined, choice).Keys.ToHashSet(StringComparer.Ordinal)
            .SetEquals(["proj_in", "audio_proj_in"]))
            throw new InvalidDataException("A multimodal adapter lost the exported names of its inputs.");
        var quantized = AliasMatrix(high + query, 12, 144) with { DType = "U8", Ggml = GgmlType.Q4_K, Length = 12 * 144 };
        if (LowRankProjection.Bind([quantized, .. AliasPair(query, columns: 256)], choice).Values.Single().Input != 256)
            throw new InvalidDataException("A packed projection used its byte stride as the number of input features.");
        foreach (WeightSlice[] invalid in new WeightSlice[][]
        {
            [quantized, .. AliasPair(query, columns: 144)],
            [.. windows, AliasMatrix(high + joined + "to_q", 12, 12)],
            [.. windows, .. AliasPair(joined + "qkv_proj", 36)],
            [.. windows, .. AliasPair("blocks.0.attn.qkv_proj", 36)],
            [.. combined[..^2]],
            [.. windows, .. combined[..2], .. AliasPair("lora_unet_audio_patchify_proj")],
            [.. windows, .. combined],
            [combined[0], combined[2], combined[3]],
            [.. combined, .. AliasPair("audio_proj_in")],
            [.. layers, .. AliasPair(key)],
            [.. adapted, .. AliasPair(high + query)],
            [.. adapted, AliasMatrix(high + "blocks.0.self_attn_q", 12, 12)],
            [.. adapted[..^1], adapted[^1] with { Name = adapted[^1].Name.Replace(low, high, StringComparison.Ordinal) }]
        }) RejectAliases(invalid, choice);
    }
}
