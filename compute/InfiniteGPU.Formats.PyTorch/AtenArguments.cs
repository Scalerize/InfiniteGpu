using System.Text.Json.Serialization;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.Formats.PyTorch;

/// <summary>Values after binding positional and keyword arguments. Omission differs from explicit None.</summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(AtenInteger), "int")]
[JsonDerivedType(typeof(AtenIntegers), "ints")]
[JsonDerivedType(typeof(AtenNumber), "number")]
[JsonDerivedType(typeof(AtenFloats), "floats")]
[JsonDerivedType(typeof(AtenComplex), "complex")]
[JsonDerivedType(typeof(AtenFlag), "bool")]
[JsonDerivedType(typeof(AtenText), "str")]
[JsonDerivedType(typeof(AtenType), "dtype")]
[JsonDerivedType(typeof(AtenNone), "none")]
public abstract record AtenArgument(string Name);
public sealed record AtenInteger(string Name, long Value) : AtenArgument(Name);
public sealed record AtenIntegers(string Name, long[] Values) : AtenArgument(Name);
public sealed record AtenNumber(string Name, double Value) : AtenArgument(Name);
public sealed record AtenFloats(string Name, float[] Values) : AtenArgument(Name);
public sealed record AtenComplex(string Name, double Real, double Imaginary) : AtenArgument(Name);
public sealed record AtenFlag(string Name, bool Value) : AtenArgument(Name);
public sealed record AtenText(string Name, string Value) : AtenArgument(Name);
public sealed record AtenType(string Name, ScalarType Value) : AtenArgument(Name);
public sealed record AtenNone(string Name) : AtenArgument(Name);

public sealed record AtenArguments(params AtenArgument[] Values)
{
    internal AtenArgument? Get(string name) => Array.Find(Values, value => value.Name == name);
    internal bool Flag(string name) => Get(name) is AtenFlag { Value: true };
    internal long Integer(string name, long fallback = 0) => Get(name) is AtenInteger i ? i.Value : fallback;
    internal long[] Axes(string name) => Get(name) switch
    {
        AtenIntegers list => list.Values,
        AtenInteger scalar => [scalar.Value],
        _ => []
    };

    internal double Number(string name, double fallback) => Get(name) switch
    {
        AtenInteger i => i.Value,
        AtenNumber n => n.Value,
        null or AtenNone => fallback,
        _ => throw new InvalidDataException("Expected a numeric attribute.")
    };

    public void Validate(LibrarySchema schema)
    {
        if (AtenOperations.IsAnyDequantize(schema))
        {
            if (Values is not []) throw new InvalidDataException("A boxed tensor list must be lowered to tensor slots.");
            return;
        }
        if (AtenOperations.IsPrivateStorage(schema))
        {
            if (schema.Overload.Contains("storage_offset", StringComparison.Ordinal)
                ? Values is not [AtenInteger { Name: "storage_offset", Value: 0 },
                    AtenIntegers { Name: "size", Values: [> 0 and <= int.MaxValue] },
                    AtenIntegers { Name: "stride", Values: [] or [1] }]
                : Values is not []) throw new InvalidDataException("Invalid private storage shape.");
            return;
        }
        // The JIT sublist signature declares only its first operand. All other
        // arguments are alternating tensor and index lists, normalized by FX.
        if (schema is { Name: "einsum", Overload: "sublist" })
        {
            if (Values is not [AtenText { Name: "equation", Value: { Length: > 0 and <= 256 } equation }] ||
                equation.Any(c => !char.IsAsciiLetter(c) && c is not ('.' or ',' or '-' or '>')))
                throw new InvalidDataException("Invalid einsum subscript list.");
            return;
        }
        if (Values == null || Values.Length > schema.Attributes.Length)
            throw new InvalidDataException("Invalid ATen attributes.");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var value in Values)
        {
            if (value == null || string.IsNullOrEmpty(value.Name) || !seen.Add(value.Name) ||
                Array.Find(schema.Attributes, a => a.Name == value.Name) is not { } attr || !Matches(attr, value, schema.Name))
                throw new InvalidDataException("Unexpected, duplicate or invalid ATen attribute.");
        }
        if (schema.Attributes.Any(a => a.Required && !seen.Contains(a.Name)))
            throw new InvalidDataException("Missing required ATen attribute.");
    }

    private static bool Matches(SchemaAttribute attribute, AtenArgument value, string operation)
    {
        if (value is AtenNone) return attribute.Nullable;
        var type = attribute.Type;
        if (type.StartsWith("Optional[", StringComparison.Ordinal)) type = type[9..^1];
        if (attribute.Name == "layout" && (operation.Contains("sparse", StringComparison.Ordinal) || operation == "_spdiags"))
            return value is AtenText { Value: "sparse_coo" or "sparse_csr" or "sparse_csc" or "sparse_bsr" or "sparse_bsc" };
        return type switch
        {
            "complex" when operation is "tensor" or "as_tensor" && attribute.Name == "t" =>
                value is AtenComplex pair && float.IsFinite((float)pair.Real) && float.IsFinite((float)pair.Imaginary),
            "int" when operation == "to" && attribute.Name == "dtype" =>
                value is AtenType { Value: ScalarType.Float32 or ScalarType.Bool or ScalarType.Int64 },
            "int" => value is AtenInteger,
            "List[int]" => value is AtenIntegers { Values.Length: <= 32 },
            "List[float]" when operation == "_test_optional_floatlist" && attribute.Name == "addends" =>
                value is AtenFloats { Values.Length: > 0 and <= 32 } items && Array.TrueForAll(items.Values, float.IsFinite),
            "MemoryFormat" when operation == "clone" && attribute.Name == "memory_format" =>
                value is AtenText { Value: "contiguous_format" },
            "List[number]" when operation == "gradient" && attribute.Name == "spacing" =>
                value is AtenIntegers { Values.Length: > 0 and <= 8 },
            "List[t]" when operation is "tensor" or "as_tensor" =>
                value is AtenIntegers { Values.Length: > 0 and <= 32 },
            "List[bool]" when operation is "_scaled_dot_product_efficient_attention_backward" or
                "_scaled_dot_product_fused_attention_overrideable_backward" && attribute.Name == "grad_input_mask" =>
                value is AtenIntegers { Values: [0 or 1, 0 or 1, 0 or 1, 0 or 1] },
            "List[bool]" when operation is "_cudnn_rnn_backward" or "miopen_rnn_backward" &&
                attribute.Name == "output_mask" => value is AtenIntegers { Values: [1,1,1,1] },
            "List[bool]" when operation is "_batch_norm_impl_index_backward" or "batch_norm_backward" &&
                attribute.Name == "output_mask" => value is AtenIntegers { Values: [1, 1, 1] },
            "List[bool]" when operation is "native_layer_norm_backward" or "native_group_norm_backward" or "native_batch_norm_backward" &&
                attribute.Name == "output_mask" =>
                value is AtenIntegers { Values: [0 or 1, 0 or 1, 0 or 1] },
            "List[bool]" when operation is "linear_backward" or "mkldnn_linear_backward" or "convolution_backward" or "_slow_conv2d_backward" &&
                attribute.Name == "output_mask" => value is AtenIntegers { Values: [1, 1, 1] },
            "List[bool]" when operation == "_sparse_mm_reduce_impl_backward" && attribute.Name == "output_mask" =>
                value is AtenIntegers { Values: [0, 1] },
            "List[bool]" when operation is "convolution_backward_overrideable" or "mps_convolution_backward" or
                "_convolution_double_backward" && attribute.Name == "output_mask" =>
                value is AtenIntegers { Values: [1,1,1] },
            "List[bool]" when operation == "mps_convolution_transpose_backward" && attribute.Name == "output_mask" =>
                value is AtenIntegers { Values: [1,1] },
            "List[bool]" when operation == "matmul_backward" && attribute.Name == "mask" =>
                value is AtenIntegers { Values: [1, 1] },
            "List[bool]" when operation is "_fused_rms_norm_backward" or "grid_sampler_2d_backward" or "grid_sampler_3d_backward" &&
                              attribute.Name == "output_mask" =>
                value is AtenIntegers { Values: [1, 1] },
            "bool" => value is AtenFlag,
            "str" when operation == "einsum" && attribute.Name == "equation" => value is AtenText { Value.Length: <= 256 },
            "str" => value is AtenText { Value.Length: <= 32 },
            "number" => value is AtenInteger or AtenFlag || value is AtenNumber n && double.IsFinite(n.Value),
            "float" => value is AtenInteger || value is AtenNumber real && double.IsFinite(real.Value),
            "Device" when operation == AtenOperations.LayerState => value is AtenText { Value: "cuda" },
            "Device" when operation == "_assert_tensor_metadata" => value is AtenText { Value: "cpu" },
            "Device" when operation is "to" or "as_tensor" or "_resize_output" or "_resize_output_" => value is AtenText { Value: "cpu" },
            "Layout" when operation == "_assert_tensor_metadata" => value is AtenText { Value: "strided" },
            "ScalarType" when operation == "_autocast_to_reduced_precision" =>
                value is AtenType { Value: ScalarType.Float16 },
            "ScalarType" when operation is "_scaled_grouped_mm" or "_scaled_grouped_mm_v2" =>
                value is AtenType { Value: ScalarType.BFloat16 },
            "ScalarType" when operation is "_sparse_semi_structured_mm" or "_sparse_semi_structured_linear"
                or "_sparse_semi_structured_addmm" or "_cslt_sparse_mm" or "_cslt_sparse_mm_search"
                => value is AtenType { Value: ScalarType.Int32 },
            "ScalarType" when operation == "_rowwise_prune" => value is AtenType { Value: ScalarType.Int64 },
            "ScalarType" when operation == "_assert_tensor_metadata" => value is AtenType
                { Value: ScalarType.Float32 or ScalarType.Float64 or ScalarType.Bool or ScalarType.Int32 or ScalarType.Int64 or ScalarType.Complex64 },
            "ScalarType" when operation is "quantize_per_tensor" or "quantize_per_tensor_dynamic" or "quantize_per_channel"
                or "_empty_affine_quantized" or "_empty_per_channel_affine_quantized" or "empty_quantized" =>
                value is AtenType { Value: ScalarType.Int8 or ScalarType.UInt8 },
            "List[__torch__.torch.classes.rnn.CellParamsBase]" when AtenOperations.IsQuantizedLayer(operation) &&
                attribute.Name == "params" => value is AtenText { Value: AtenOperations.LayerPackFormat },
            "ScalarType" when operation == "quantized_lstm" && attribute.Name == "dtype" =>
                value is AtenType { Value: ScalarType.Float16 },
            "ScalarType" when operation == AtenOperations.LayerState => value is AtenType { Value: ScalarType.UInt8 },
            "ScalarType" => value is AtenType { Value: ScalarType.Float32 } ||
            operation is "view" or "view_copy" && value is AtenType { Value: ScalarType.Int32 } ||
            operation is "randint" or "randint_like" or "randperm" && value is AtenType { Value: ScalarType.Int64 } ||
            operation == "_to_copy" && value is AtenType { Value: ScalarType.Complex64 } ||
            operation == "new_zeros" && value is AtenType { Value: ScalarType.Int32 or ScalarType.Complex64 or
                ScalarType.Float64 or ScalarType.UInt8 } ||
            operation is "new_full" or "new_ones" or "new_zeros" or "full" or "ones" or "zeros" or
                "tensor" or "as_tensor" or "scalar_tensor" && value is AtenType { Value: ScalarType.Int64 or ScalarType.Bool } ||
            operation is "eye" or "arange" or "range" or "triu_indices" or "tril_indices" && value is AtenType { Value: ScalarType.Int64 } ||
                operation is "to" or "_to_copy" && value is AtenType { Value: ScalarType.Bool or ScalarType.Int64 },
            _ => false
        };
    }
}

public sealed record AtenLiteral(ScalarType Type, byte[] Bytes, int VectorLength = 0);

/// <summary>Operand slots address the original tensor inputs followed by the additional scalar constants.</summary>
public sealed record AtenBinding(PortableOperation Operation, int[] Operands, AtenLiteral[] Constants, TensorSpec Result);
