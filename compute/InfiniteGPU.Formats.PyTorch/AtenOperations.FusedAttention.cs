using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.Formats.PyTorch;

public static partial class AtenOperations
{
    // Tensor-only, dense projections of the pinned tuples. The rest of the forward
    // tuple contains implementation-specific RNG state and/or variable lengths.
    public static int DenseAttentionArity(string name) => name switch
    {
        "_cudnn_attention_backward" => 3,
        "_cudnn_attention_forward" => 9,
        "_efficient_attention_backward" => 4,
        "_efficient_attention_forward" => 6,
        "_flash_attention_backward" => 3,
        "_flash_attention_forward" => 5,
        "_scaled_dot_product_attention_math_for_mps" => 2,
        "_scaled_dot_product_cudnn_attention" => 9,
        "_scaled_dot_product_cudnn_attention_backward" => 3,
        "_scaled_dot_product_efficient_attention" => 4,
        "_scaled_dot_product_efficient_attention_backward" => 4,
        "_scaled_dot_product_flash_attention" => 9,
        "_scaled_dot_product_flash_attention_backward" => 3,
        "_scaled_dot_product_fused_attention_overrideable" => 9,
        "_scaled_dot_product_fused_attention_overrideable_backward" => 4,
        _ => 0
    };

    public static bool ProjectsAttention(string name) =>
        DenseAttentionArity(name) > 2 && !name.EndsWith("_backward", StringComparison.Ordinal);

    public static bool DenseAttentionMetadata(string port) =>
        port is "cum_seq_q" or "cum_seq_k" or "cu_seqlens_q" or "cu_seqlens_k" or
            "seqlen_k" or "seqused_k" or "alibi_slopes";

    private static bool DenseAttentionContract(LibrarySchema schema)
    {
        int arity = DenseAttentionArity(schema.Name);
        if (arity == 0 || schema.Outputs.Length != arity) return false;
        for (int i = 0; i < arity; ++i)
        {
            bool size = arity == 9 && i is 4 or 5 || arity == 6 && i >= 4;
            if (schema.Outputs[i].Type != (size ? "int" : "Tensor") ||
                schema.Outputs[i].Out || schema.Outputs[i].Alias != null) return false;
        }
        return true;
    }

    private static AtenBinding DenseAttention(LibrarySchema schema, IReadOnlyList<TensorSpec> inputs,
        AtenArguments attributes, int output)
    {
        string name = schema.Name;
        if (attributes.Number("dropout_p", 0) != 0 || attributes.Flag("return_debug_mask") ||
            attributes.Flag("shared_storage_dqdkdv") || attributes.Get("window_size") is not (null or AtenNone) ||
            attributes.Get("window_size_left") is not (null or AtenNone) ||
            attributes.Get("window_size_right") is not (null or AtenNone) ||
            attributes.Get("num_splits_key") is not (null or AtenNone)) throw Unsupported();

        bool backward = name.EndsWith("_backward", StringComparison.Ordinal);
        bool sequence = name is "_efficient_attention_forward" or "_efficient_attention_backward" or
            "_flash_attention_forward" or "_flash_attention_backward";
        bool cudnn = name is "_scaled_dot_product_cudnn_attention" or "_scaled_dot_product_cudnn_attention_backward"
            or "_cudnn_attention_forward" or "_cudnn_attention_backward";
        bool efficient = name is "_scaled_dot_product_efficient_attention" or
            "_scaled_dot_product_efficient_attention_backward" or "_efficient_attention_forward" or
            "_efficient_attention_backward";
        bool flash = name is "_scaled_dot_product_flash_attention" or "_scaled_dot_product_flash_attention_backward"
            or "_flash_attention_forward" or "_flash_attention_backward";
        int start = backward ? 1 : 0;
        int sequenceAxis = sequence ? 1 : 2;
        if (inputs.Count < start + 3 || inputs[start].Dimensions.Length != 4 ||
            inputs[start + 1].Dimensions.Length != 4 || inputs[start + 2].Dimensions.Length != 4) throw Invalid();
        long queries = inputs[start].Dimensions[sequenceAxis], keys = inputs[start + 1].Dimensions[sequenceAxis];
        if (attributes.Integer("max_q", queries) != queries || attributes.Integer("max_k", keys) != keys ||
            attributes.Integer("max_seqlen_q", queries) != queries || attributes.Integer("max_seqlen_k", keys) != keys)
            throw Invalid();

        long mask = attributes.Integer("custom_mask_type");
        bool causal = attributes.Flag("is_causal") || mask == 1;
        if (mask is < 0 or > 1 || causal && flash && queries != keys) throw Unsupported();
        float? scale = attributes.Get("scale") is null or AtenNone ? null : FloatLiteral(attributes.Get("scale"));
        bool biased;
        int[] operands;
        if (!backward)
        {
            if (output > 1 || inputs.Count is not (3 or 4) ||
                output == 1 && (efficient || cudnn) && !attributes.Flag("compute_log_sumexp"))
                throw Unsupported();
            // The CUDA efficient kernel pads row statistics in groups of 32. A padding
            // lane is not an observable log-sum-exp, so expose only full blocks.
            if (efficient && output == 1 && queries % 32 != 0) throw Unsupported();
            biased = inputs.Count == 4;
            operands = biased ? [0, 1, 2, 3] : [0, 1, 2];
        }
        else
        {
            // At dropout=0 the generator state is not read. It must not be used as a
            // score, and the original arguments must not be sent over the network.
            if (inputs.Count is not (8 or 9)) throw Invalid();
            biased = inputs.Count == 9;
            int rng = cudnn ? 6 : inputs.Count - 2;
            if (!GeneratorWord(inputs[rng]) || !GeneratorWord(inputs[rng + 1])) throw Unsupported();
            if (attributes.Get("grad_input_mask") is AtenIntegers enabled && enabled.Values[output] == 0 ||
                output == 3 && (!biased || name == "_efficient_attention_backward" &&
                    !attributes.Flag("bias_requires_grad"))) throw Unsupported();
            operands = !biased ? [0, 1, 2, 3, 4, 5] : cudnn
                ? [0, 1, 2, 3, 4, 5, 8] : [0, 1, 2, 3, 5, 6, 4];
        }
        if (biased && (flash || causal)) throw Unsupported();
        var layer = new Attention(causal, scale, biased);
        var layout = sequence ? AttentionResultLayoutKind.SequenceMajor :
            cudnn ? AttentionResultLayoutKind.HeadMajorColumn : AttentionResultLayoutKind.HeadMajor;
        var projection = new AttentionResult(layer, output, backward, layout);
        var result = RegionShapes.Infer(projection, [.. operands.Select(i => inputs[i])]);
        return new(projection, operands, [], result);

        static bool GeneratorWord(TensorSpec spec) => spec.Type == ScalarType.Int64 &&
            spec.Dimensions is [] or [1] or [2] && !spec.VariableAxis.HasValue;
    }
}
