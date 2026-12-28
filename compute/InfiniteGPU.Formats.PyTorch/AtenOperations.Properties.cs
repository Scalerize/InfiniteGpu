using System.Collections.Frozen;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.Formats.PyTorch;

public static partial class AtenOperations
{
    private static readonly FrozenDictionary<(string Name, string Overload), TensorProperty> Properties =
        new Dictionary<(string, string), TensorProperty>
        {
            [("dim", "")] = TensorProperty.Rank,
            [("_tensor_to_list", "")] = TensorProperty.IntegerList,
            [("_choose_qparams_per_tensor", "")] = TensorProperty.QuantizationParameters,
            [("get_device", "")] = TensorProperty.DeviceIndex,
            [("cudnn_is_acceptable", "")] = TensorProperty.CudnnAcceptable,
            [("is_distributed", "")] = TensorProperty.Distributed,
            [("is_pinned", "")] = TensorProperty.Pinned,
            [("retains_grad", "")] = TensorProperty.RetainsGradient,
            [("is_leaf", "")] = TensorProperty.Leaf,
            [("is_inference", "")] = TensorProperty.Inference,
            [("_is_zerotensor", "")] = TensorProperty.ZeroTensor,
            [("output_nr", "")] = TensorProperty.OutputNumber,
            [("_version", "")] = TensorProperty.Version,
            [("equal", "")] = TensorProperty.AllEqual,
            [("allclose", "")] = TensorProperty.AllClose,
            [("_nested_tensor_from_mask_left_aligned", "")] = TensorProperty.LeftAligned,
            [("item", "")] = TensorProperty.Item,
            [("_local_scalar_dense", "")] = TensorProperty.Item,
            [("is_nonzero", "")] = TensorProperty.AsBoolean,
            [("Bool", "Tensor")] = TensorProperty.AsBoolean,
            [("Int", "Tensor")] = TensorProperty.AsInteger,
            [("Float", "Tensor")] = TensorProperty.AsFloat,
            [("IntImplicit", "")] = TensorProperty.ImplicitInteger,
            [("FloatImplicit", "")] = TensorProperty.ImplicitFloat,
            [("ScalarImplicit", "")] = TensorProperty.ImplicitScalar,
            [("ComplexImplicit", "")] = TensorProperty.ImplicitComplex,
            [("Complex", "Tensor_Tensor")] = TensorProperty.ComplexParts,
            [("Complex", "Tensor_bool")] = TensorProperty.ComplexReal,
            [("Complex", "Tensor_int")] = TensorProperty.ComplexReal,
            [("Complex", "Tensor_float")] = TensorProperty.ComplexReal,
            [("Complex", "bool_Tensor")] = TensorProperty.ComplexImaginary,
            [("Complex", "int_Tensor")] = TensorProperty.ComplexImaginary,
            [("Complex", "float_Tensor")] = TensorProperty.ComplexImaginary,
            [("_debug_has_internal_overlap", "")] = TensorProperty.InternalOverlap,
            [("_has_compatible_shallow_copy_type", "")] = TensorProperty.ShallowCopy,
            [("_has_same_storage_numel", "")] = TensorProperty.SameStorageElements,
            [("is_set_to", "")] = TensorProperty.SameStorageView,
            [("is_neg", "")] = TensorProperty.NegativeView,
            [("is_coalesced", "")] = TensorProperty.Coalesced,
            [("_nested_get_ragged_idx", "")] = TensorProperty.RaggedAxis,
            [("_nested_get_min_seqlen", "")] = TensorProperty.CachedMinimumShape,
            [("_nested_get_max_seqlen", "")] = TensorProperty.CachedMaximumShape,
            [("_validate_compressed_sparse_indices", "")] = TensorProperty.CheckCompressedIndices,
            [("_validate_sparse_bsc_tensor_args", "")] = TensorProperty.CheckBlockColumns,
            [("_validate_sparse_bsr_tensor_args", "")] = TensorProperty.CheckBlockRows,
            [("_validate_sparse_compressed_tensor_args", "")] = TensorProperty.CheckCompressedMatrix,
            [("_validate_sparse_coo_tensor_args", "")] = TensorProperty.CheckCoordinates,
            [("_validate_sparse_csc_tensor_args", "")] = TensorProperty.CheckColumns,
            [("_validate_sparse_csr_tensor_args", "")] = TensorProperty.CheckRows,
            [("_linalg_check_errors", "")] = TensorProperty.CheckLinearStatus,
            [("_assert_async", "")] = TensorProperty.AssertAsync,
            [("_assert_async", "msg")] = TensorProperty.AssertAsync,
            [("_assert_tensor_metadata", "")] = TensorProperty.AssertMetadata,
            [("_functional_assert_async", "msg")] = TensorProperty.AssertWithDependency,
            [("_functional_assert_scalar", "")] = TensorProperty.AssertScalarWithDependency,
            [("_functional_sym_constrain_range", "")] = TensorProperty.RangeWithDependency,
            [("_functional_sym_constrain_range_for_size", "")] = TensorProperty.SizeWithDependency,
            [("sparse_dim", "")] = TensorProperty.SparseAxes,
            [("dense_dim", "")] = TensorProperty.DenseAxes,
            [("_dimI", "")] = TensorProperty.CooSparseAxes,
            [("_dimV", "")] = TensorProperty.CooDenseAxes,
            [("_nnz", "")] = TensorProperty.StoredEntries,
            [("_sparse_compressed_tensor_with_dims", "")] = TensorProperty.CompressedAllocation,
            [("element_size", "")] = TensorProperty.ElementSize,
            [("is_non_overlapping_and_dense", "")] = TensorProperty.NonOverlappingAndDense,
            [("sym_is_contiguous", "")] = TensorProperty.IsContiguous,
            [("is_strides_like_format", "")] = TensorProperty.MatchesStrides,
            [("size", "")] = TensorProperty.Dimensions,
            [("sym_size", "")] = TensorProperty.Dimensions,
            [("size", "int")] = TensorProperty.Dimension,
            [("sym_size", "int")] = TensorProperty.Dimension,
            [("stride", "")] = TensorProperty.Strides,
            [("sym_stride", "")] = TensorProperty.Strides,
            [("stride", "int")] = TensorProperty.Stride,
            [("sym_stride", "int")] = TensorProperty.Stride,
            [("numel", "")] = TensorProperty.ElementCount,
            [("sym_numel", "")] = TensorProperty.ElementCount,
            [("storage_offset", "")] = TensorProperty.StorageOffset,
            [("sym_storage_offset", "")] = TensorProperty.StorageOffset,
            [("len", "Tensor")] = TensorProperty.FirstDimension,
            [("is_contiguous", "")] = TensorProperty.IsContiguous,
            [("is_contiguous", "memory_format")] = TensorProperty.IsContiguous,
            [("is_signed", "")] = TensorProperty.IsSigned,
            [("is_floating_point", "")] = TensorProperty.IsFloatingPoint,
            [("is_complex", "")] = TensorProperty.IsComplex,
            [("is_conj", "")] = TensorProperty.IsConjugated,
            [("q_scale", "")] = TensorProperty.QuantizationScale,
            [("q_zero_point", "")] = TensorProperty.QuantizationZeroPoint,
            [("q_per_channel_axis", "")] = TensorProperty.ChannelAxis,
            [("qscheme", "")] = TensorProperty.QuantizationScheme,
            [("is_same_size", "")] = TensorProperty.SameShape
        }.ToFrozenDictionary();

    public static IEnumerable<(string Name, string Overload)> PropertySignatures => Properties.Keys;

    public static TensorProperty? PropertyKind(LibrarySchema schema)
    {
        if (schema is { Name: "_sparse_compressed_tensor_with_dims", Overload: "", WritesState: false,
                Inputs.Length: 0, Outputs: [{ Type: "Tensor", Alias: null, Nullable: false }],
                Attributes: [{ Name: "nnz" }, { Name: "dense_dim" }, { Name: "size" },
                    { Name: "blocksize" }, { Name: "index_dtype" }, { Name: "dtype" },
                    { Name: "layout" }, { Name: "device" }, { Name: "pin_memory" }] } &&
            ReferenceEquals(Resolve(schema.Name, ""), schema)) return TensorProperty.CompressedAllocation;
        if (schema is { Name: "_choose_qparams_per_tensor", Overload: "", WritesState: false,
                Inputs: [{ Type: "Tensor", List: false, Nullable: false, Alias: null, Position: 0 }],
                Attributes: [{ Name: "reduce_range", Type: "bool", Position: 1, Default: "false" }],
                Outputs: [{ Type: "float" }, { Type: "int" }] } &&
            ReferenceEquals(Resolve(schema.Name, ""), schema)) return TensorProperty.QuantizationParameters;
        if (schema is { Domain: "aten", Dialect: "aten", Since: null, Deprecated: false, WritesState: false } &&
            Properties.TryGetValue((schema.Name, schema.Overload), out var guard) && TensorAssertions.Handles(guard) &&
            ReferenceEquals(schema, Resolve(schema.Name, schema.Overload)) &&
            schema.Inputs.All(p => p.Type == "Tensor" && !p.Nullable && !p.List && p.Alias == null && !p.Out))
        {
            if (TensorAssertions.ReturnsDependency(guard))
                return schema.Outputs is [{ Type: "Tensor", Alias: null, Nullable: false, List: false, Out: false }] &&
                    schema.Inputs is [.., { Name: "dep_token" }] &&
                    schema.Inputs.Length == (guard == TensorProperty.AssertWithDependency ? 2 : 1) ? guard : null;
            if (schema.Outputs.Length != 0) return null;
            return schema.Inputs.Length == (guard switch
            {
                TensorProperty.CheckLinearStatus or TensorProperty.AssertMetadata or TensorProperty.AssertAsync => 1,
                TensorProperty.CheckCoordinates or TensorProperty.CheckCompressedIndices => 2,
                _ => 3
            }) ? guard : null;
        }
        if (schema is not { Domain: "aten", Dialect: "aten", Since: null, Deprecated: false, WritesState: false,
                Outputs.Length: 1, Inputs.Length: 1 or 2 } ||
            !Properties.TryGetValue((schema.Name, schema.Overload), out var property) ||
            !ReferenceEquals(schema, Resolve(schema.Name, schema.Overload)) ||
            schema.Inputs.Length != (property is TensorProperty.SameShape or TensorProperty.ComplexParts or
                TensorProperty.AllEqual or TensorProperty.AllClose or TensorProperty.LeftAligned or
                TensorProperty.SameStorageView or TensorProperty.SameStorageElements or TensorProperty.ShallowCopy ? 2 : 1) ||
            schema.Inputs.Any(p => p.Type != "Tensor" || p.Nullable || p.List || p.Alias != null) ||
            schema.Outputs[0].Alias != null) return null;
        bool optional = schema.Name == "sym_is_contiguous";
        if (property == TensorProperty.Pinned)
            return schema.Attributes is [{ Name: "device", Position: 1, Required: false, HasDefault: true,
                Nullable: true, List: false }] ? property : null;
        if (property == TensorProperty.AllClose)
            return schema.Attributes is [
                { Name: "rtol", Type: "float", Position: 2, Required: false, HasDefault: true },
                { Name: "atol", Type: "float", Position: 3, Required: false, HasDefault: true },
                { Name: "equal_nan", Type: "bool", Position: 4, Required: false, HasDefault: true }] ? property : null;
        if (property is TensorProperty.ComplexReal or TensorProperty.ComplexImaginary)
        {
            int position = property == TensorProperty.ComplexReal ? 1 : 0;
            return schema.Attributes is [{ Required: true, HasDefault: false, Nullable: false,
                List: false, Type: "float" or "bool" or "int" } value] &&
                value.Position == position && schema.Inputs[0].Position == 1 - position &&
                schema.Overload == (position == 1 ? "Tensor_" + value.Type : value.Type + "_Tensor")
                ? property : null;
        }
        bool format = optional || schema.Name == "is_strides_like_format" || schema.Overload == "memory_format";
        bool argument = format || schema.Overload == "int";
        if (schema.Attributes.Length != (argument ? 1 : 0)) return null;
        if (argument && (schema.Attributes[0] is not { List: false, Nullable: false, Position: 1 } attr ||
            attr.Required == optional || attr.HasDefault != optional ||
            attr.Type != (format ? "MemoryFormat" : "int"))) return null;
        return property;
    }
}
