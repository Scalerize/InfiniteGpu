using System.Collections.Frozen;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Formats.PyTorch;

public static partial class AtenOperations
{
    // Exact destination overloads only. Slot ownership is checked separately
    // on the sender and broker, before a mutable call can use the pure lowering.
    public static bool IsScanHelper(LibrarySchema schema) => schema.Name is "_cummax_helper" or "_cummin_helper";

    private static LibrarySchema? ScanFunction(LibrarySchema source)
    {
        if (source is not { Overload: "", Mutable: true, Outputs.Length: 0,
            Inputs: [{ Name: "self", Type: "Tensor", Alias: null },
                { Name: "values", Type: "Tensor", Alias: { Write: true, Before: ["a"], After: ["a"] } },
                { Name: "indices", Type: "Tensor", Alias: { Write: true, Before: ["b"], After: ["b"] } }],
            Attributes: [{ Name: "dim", Type: "int", Position: 3 }] } ||
            !ReferenceEquals(source, Resolve(source.Name, ""))) return null;
        return Resolve(source.Name == "_cummin_helper" ? "cummin" : "cummax", "");
    }

    private static class OutputTuples
    {
        internal static readonly FrozenDictionary<(string Name, string Overload), string> Sources =
            new Dictionary<(string, string), string>
            {
                [("_cudnn_ctc_loss", "out")] = "",
                [("_ctc_loss", "out")] = "",
                [("_unique", "out")] = "",
                [("_unique2", "out")] = "",
                [("unique_dim", "out")] = "",
                [("unique_consecutive", "out")] = "",
                [("unique_dim_consecutive", "out")] = "",
                [("_pack_padded_sequence", "out")] = "",
                [("_ctc_loss", "Tensor_out")] = "Tensor",
                [("_thnn_fused_gru_cell", "out")] = "",
                [("_thnn_fused_lstm_cell", "out")] = "",
                [("_thnn_fused_gru_cell_backward", "out")] = "",
                [("_thnn_fused_lstm_cell_backward_impl", "out")] = "",
                [("_aminmax", "out")] = "",
                [("linear_backward", "out")] = "",
                [("matmul_backward", "out")] = "",
                [("convolution_backward_overrideable", "out")] = "",
                [("mps_convolution_backward", "out")] = "",
                [("mps_convolution_transpose_backward", "out")] = "",
                [("cudnn_grid_sampler_backward", "out")] = "",
                [("convolution_backward", "out")] = "",
                [("_slow_conv2d_backward", "output_mask_out")] = "output_mask",
                [("_slow_conv2d_backward", "grad_input")] = "output_mask",
                [("log_sigmoid_forward", "output")] = "",
                [("native_dropout", "out")] = "",
                [(FusedDropout, "out")] = "",
                [("multilabel_margin_loss_forward", "output")] = "",
                [("histogram", "bin_ct_out")] = "bin_ct",
                [("histogram", "bins_tensor_out")] = "bins_tensor",
                [("_linalg_det", "result")] = "",
                [("_fake_quantize_per_tensor_affine_cachemask_tensor_qparams", "out")] = "",
                [("fake_quantize_per_channel_affine_cachemask", "out")] = "",
                [("fake_quantize_per_tensor_affine_cachemask", "out")] = "",
                [("linalg_eig", "out")] = "",
                [("linalg_ldl_factor", "out")] = "",
                [("linalg_ldl_factor_ex", "out")] = "",
                [("linalg_lstsq", "out")] = "",
                [("_linalg_eigh", "eigenvalues")] = "",
                [("_linalg_slogdet", "sign")] = "",
                [("_linalg_solve_ex", "result")] = "",
                [("_linalg_svd", "U")] = "",
                [("geqrf", "a")] = "",
                [("linalg_cholesky_ex", "L")] = "",
                [("linalg_eigh", "eigvals")] = "",
                [("linalg_inv_ex", "inverse")] = "",
                [("linalg_lu", "out")] = "",
                [("linalg_lu_factor", "out")] = "",
                [("linalg_lu_factor_ex", "out")] = "",
                [("linalg_qr", "out")] = "",
                [("linalg_slogdet", "out")] = "",
                [("slogdet", "out")] = "",
                [("linalg_solve_ex", "out")] = "",
                [("linalg_svd", "U")] = "",
                [("lu_unpack", "out")] = "",
                [("qr", "Q")] = "",
                [("svd", "U")] = "",
                [("triangular_solve", "X")] = "",
                [("_aminmax", "dim_out")] = "dim",
                [("aminmax", "out")] = "",
                [("max", "dim_max")] = "dim",
                [("min", "dim_min")] = "dim",
                [("_embedding_bag", "out")] = "",
                [("_embedding_bag_forward_only", "out")] = "",
                [("median", "dim_values")] = "dim",
                [("nanmedian", "dim_values")] = "dim",
                [("kthvalue", "values")] = "",
                [("mode", "values")] = "",
                [("frexp", "Tensor_out")] = "Tensor",
                [("topk", "values")] = "",
                [("sort", "values")] = "",
                [("sort", "values_stable")] = "stable",
                [("std_mean", "correction_out")] = "correction",
                [("var_mean", "correction_out")] = "correction",
                [("_weight_norm_interface", "out")] = "",
                [("_weight_norm_interface_backward", "out")] = "",
                [("cummax", "out")] = "",
                [("cummin", "out")] = "",
                [("adaptive_max_pool2d", "out")] = "",
                [("fractional_max_pool2d", "output")] = "",
                [("fractional_max_pool3d", "output")] = "",
                [("adaptive_max_pool3d", "out")] = "",
                [("max_pool2d_with_indices", "out")] = "",
                [("max_pool3d_with_indices", "out")] = "",
                [("native_layer_norm", "out")] = "",
                [("grid_sampler_2d_backward", "out")] = "",
                [("grid_sampler_3d_backward", "out")] = "",
                [("native_layer_norm_backward", "out")] = "",
                [("native_group_norm", "out")] = "",
                [("batch_norm_stats", "out")] = "",
                [("batch_norm_update_stats", "out")] = "",
                [("batch_norm_gather_stats", "out")] = "",
                [("batch_norm_gather_stats_with_counts", "out")] = "",
                [("batch_norm_backward_reduce", "out")] = "",
                [("native_batch_norm", "out")] = "",
                [("_native_batch_norm_legit", "no_stats_out")] = "no_stats",
                [("native_batch_norm_backward", "out")] = "",
                [("native_group_norm_backward", "out")] = "",
                [("nll_loss_forward", "output")] = "",
                [("nll_loss2d_forward", "output")] = "",
                [("_transform_bias_rescale_qkv", "out")] = "",
                [("_native_multi_head_attention", "out")] = "",
                [("mkldnn_linear_backward", "out")] = "",
                [("mkldnn_linear_backward_weights", "out")] = "",
            }.ToFrozenDictionary();
    }

    private static LibrarySchema? TupleEquivalent(LibrarySchema mutation)
    {
        var key = (mutation.Name, mutation.Overload);
        if (mutation is not { Mutable: true, Deprecated: false, Outputs.Length: 2 or 3 or 4 or 5 } ||
            !OutputTuples.Sources.TryGetValue(key, out string? original) ||
            !ReferenceEquals(mutation, Resolve(mutation.Name, mutation.Overload)) ||
            !Operations.TryGetValue(key, out var kind) ||
            Resolve(mutation.Name, original) is not { WritesState: false } pure || Kind(pure) != kind ||
            !HasTensorProjections(pure, kind) || pure.Outputs.Length != mutation.Outputs.Length ||
            mutation.Inputs.Length != pure.Inputs.Length + mutation.Outputs.Length ||
            !mutation.Inputs.AsSpan()[..pure.Inputs.Length].SequenceEqual(pure.Inputs) ||
            !TupleAttributes(mutation, pure)) return null;

        for (int i = 0; i < mutation.Outputs.Length; ++i)
        {
            var destination = mutation.Inputs[pure.Inputs.Length + i];
            var result = mutation.Outputs[i];
            string alias = i switch { 0 => "a", 1 => "b", 2 => "c", 3 => "d", _ => "e" };
            if (!destination.Out || destination.Position != pure.Inputs.Length + mutation.Attributes.Length + i ||
                result.Out || result.Position != i || !Write(destination, alias) || !Write(result, alias)) return null;
        }
        return pure;

        static bool Write(SchemaPort port, string alias) => port is
            { Type: "Tensor", Nullable: false, List: false, Alias: { Write: true, Before: [var before], After: [var after] } }
            && before == alias && after == alias;
    }

    private static bool TupleAttributes(LibrarySchema mutation, LibrarySchema pure) =>
        mutation is { Name: "_slow_conv2d_backward", Overload: "grad_input" }
            ? mutation.Attributes.Length == 3 && pure.Attributes is [_, _, _,
                { Name: "output_mask", Type: "List[bool]", Position: 6, Arity: 3, Required: true }] &&
                mutation.Attributes.AsSpan().SequenceEqual(pure.Attributes.AsSpan(0, 3)) &&
                mutation.Inputs is [_, _, _, { Name: "grad_input" }, { Name: "grad_weight" }, { Name: "grad_bias" }]
            : mutation.Attributes.SequenceEqual(pure.Attributes);
}
