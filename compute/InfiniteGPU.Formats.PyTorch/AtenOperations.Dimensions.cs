using System.Collections.Frozen;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Formats.PyTorch;

public static partial class AtenOperations
{
    // Each named overload has its own pinned contract. The sender resolves names before
    // constructing the positional call, so devices use the existing numeric kernels.
    private static readonly FrozenDictionary<(string Name, string Overload), (string Name, string Overload)> DimensionMap =
        new Dictionary<(string, string), (string, string)>
        {
            [("_sparse_log_softmax", "Dimname")] = ("_sparse_log_softmax", "int"),
            [("_sparse_softmax", "Dimname")] = ("_sparse_softmax", "int"),
            [("align_as", "")] = ("permute", ""),
            [("align_tensors", "")] = ("permute", ""),
            [("align_to", "")] = ("permute", ""),
            [("align_to", "ellipsis_idx")] = ("permute", ""),
            [("all", "dimname")] = ("all", "dim"),
            [("all", "dimname_out")] = ("all", "out"),
            [("any", "dimname")] = ("any", "dim"),
            [("any", "dimname_out")] = ("any", "out"),
            [("argsort", "dimname")] = ("argsort", ""),
            [("cat", "names")] = ("cat", ""),
            [("cat", "names_out")] = ("cat", "out"),
            [("concat", "names")] = ("concat", ""),
            [("concat", "names_out")] = ("concat", "out"),
            [("concatenate", "names")] = ("concatenate", ""),
            [("concatenate", "names_out")] = ("concatenate", "out"),
            [("cummax", "dimname")] = ("cummax", ""),
            [("cummax", "dimname_out")] = ("cummax", "out"),
            [("cummin", "dimname")] = ("cummin", ""),
            [("cummin", "dimname_out")] = ("cummin", "out"),
            [("cumprod", "dimname")] = ("cumprod", ""),
            [("cumprod", "dimname_out")] = ("cumprod", "out"),
            [("cumprod_", "dimname")] = ("cumprod_", ""),
            [("cumsum", "dimname")] = ("cumsum", ""),
            [("cumsum", "dimname_out")] = ("cumsum", "out"),
            [("cumsum_", "dimname")] = ("cumsum_", ""),
            [("diagonal", "Dimname")] = ("diagonal", ""),
            [("empty", "names")] = ("empty", "memory_format"),
            [("empty", "names_out")] = ("empty", "out"),
            [("flatten", "DimnameList")] = ("flatten", "using_ints"),
            [("flatten", "named_out_dim")] = ("flatten", "using_ints"),
            [("flatten", "using_names")] = ("flatten", "using_ints"),
            [("gather", "dimname")] = ("gather", ""),
            [("gather", "dimname_out")] = ("gather", "out"),
            [("index_add", "dimname")] = ("index_add", ""),
            [("index_copy", "dimname")] = ("index_copy", ""),
            [("index_copy_", "dimname")] = ("index_copy_", ""),
            [("index_fill", "Dimname_Scalar")] = ("index_fill", "int_Scalar"),
            [("index_fill", "Dimname_Tensor")] = ("index_fill", "int_Tensor"),
            [("index_fill_", "Dimname_Scalar")] = ("index_fill_", "int_Scalar"),
            [("index_fill_", "Dimname_Tensor")] = ("index_fill_", "int_Tensor"),
            [("index_select", "dimname")] = ("index_select", ""),
            [("index_select", "dimname_out")] = ("index_select", "out"),
            [("kthvalue", "dimname")] = ("kthvalue", ""),
            [("kthvalue", "dimname_out")] = ("kthvalue", "values"),
            [("log_softmax", "Dimname")] = ("log_softmax", "int"),
            [("logcumsumexp", "dimname")] = ("logcumsumexp", ""),
            [("logcumsumexp", "dimname_out")] = ("logcumsumexp", "out"),
            [("logsumexp", "names")] = ("logsumexp", ""),
            [("logsumexp", "names_out")] = ("logsumexp", "out"),
            [("max", "names_dim")] = ("max", "dim"),
            [("max", "names_dim_max")] = ("max", "dim_max"),
            [("mean", "names_dim")] = ("mean", "dim"),
            [("mean", "names_out")] = ("mean", "out"),
            [("median", "names_dim")] = ("median", "dim"),
            [("median", "names_dim_values")] = ("median", "dim_values"),
            [("min", "names_dim")] = ("min", "dim"),
            [("min", "names_dim_min")] = ("min", "dim_min"),
            [("mode", "dimname")] = ("mode", ""),
            [("mode", "dimname_out")] = ("mode", "values"),
            [("nanmedian", "names_dim")] = ("nanmedian", "dim"),
            [("nanmedian", "names_dim_values")] = ("nanmedian", "dim_values"),
            [("norm", "names_ScalarOpt_dim")] = ("norm", "ScalarOpt_dim"),
            [("norm", "names_ScalarOpt_dim_dtype")] = ("norm", "ScalarOpt_dim_dtype"),
            [("norm", "names_dtype_out")] = ("norm", "dtype_out"),
            [("norm", "names_out")] = ("norm", "out"),
            [("prod", "Dimname_out")] = ("prod", "int_out"),
            [("prod", "dim_Dimname")] = ("prod", "dim_int"),
            [("refine_names", "")] = ("alias", ""),
            [("rename", "")] = ("alias", ""),
            [("rename_", "")] = ("alias", ""),
            [("scatter", "dimname_src")] = ("scatter", "src"),
            [("scatter", "dimname_value")] = ("scatter", "value"),
            [("scatter_add", "dimname")] = ("scatter_add", ""),
            [("select", "Dimname")] = ("select", "int"),
            [("size", "Dimname")] = ("size", "int"),
            [("softmax", "Dimname")] = ("softmax", "int"),
            [("sort", "dimname")] = ("sort", ""),
            [("sort", "dimname_stable")] = ("sort", "stable"),
            [("sort", "dimname_values")] = ("sort", "values"),
            [("sort", "dimname_values_stable")] = ("sort", "values_stable"),
            [("squeeze", "dimname")] = ("squeeze", "dim"),
            [("squeeze_", "dimname")] = ("squeeze_", "dim"),
            [("std", "correction_names")] = ("std", "correction"),
            [("std", "correction_names_out")] = ("std", "correction_out"),
            [("std", "names_dim")] = ("std", "dim"),
            [("std", "names_out")] = ("std", "out"),
            [("std_mean", "correction_names")] = ("std_mean", "correction"),
            [("std_mean", "names_dim")] = ("std_mean", "dim"),
            [("stride", "Dimname")] = ("stride", "int"),
            [("sum", "DimnameList_out")] = ("sum", "IntList_out"),
            [("sum", "dim_DimnameList")] = ("sum", "dim_IntList"),
            [("transpose", "Dimname")] = ("transpose", "int"),
            [("unbind", "Dimname")] = ("unbind", "int"),
            [("unflatten", "Dimname")] = ("unflatten", "int"),
            [("var", "correction_names")] = ("var", "correction"),
            [("var", "correction_names_out")] = ("var", "correction_out"),
            [("var", "names_dim")] = ("var", "dim"),
            [("var", "names_out")] = ("var", "out"),
            [("var_mean", "correction_names")] = ("var_mean", "correction"),
            [("var_mean", "names_dim")] = ("var_mean", "dim"),
        }.ToFrozenDictionary();

    public static IEnumerable<(string Name, string Overload)> DimensionSignatures => DimensionMap.Keys;

    public static bool HasDimensionNames(string name, string overload) => DimensionMap.ContainsKey((name, overload));

    public static LibrarySchema? PositionalSchema(LibrarySchema schema)
    {
        if (schema is not { Dialect: "aten", Domain: "aten", Deprecated: false, Since: null } ||
            !DimensionMap.TryGetValue((schema.Name, schema.Overload), out var target) ||
            !ReferenceEquals(schema, Resolve(schema.Name, schema.Overload))) return null;
        return Resolve(target.Name, target.Overload) ?? throw new InvalidDataException("Missing positional overload.");
    }
}
