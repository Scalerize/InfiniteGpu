using System.Collections.Frozen;
using InfiniteGPU.Compute.Operators;
using C = InfiniteGPU.Compute.Operators.CollectionFunction;

namespace InfiniteGPU.Formats.PyTorch;

public static partial class AtenOperations
{
    private static readonly FrozenDictionary<(string Name, string Overload), CollectionFunction> Collections =
        CollectionTable();

    public static IEnumerable<(string Name, string Overload)> CollectionSignatures => Collections.Keys;

    private static FrozenDictionary<(string Name, string Overload), CollectionFunction> CollectionTable()
    {
        var result = new Dictionary<(string, string), CollectionFunction>
        {
            [("Delete", "t")] = C.ListDelete,
            [("Size", "")] = C.ListSize,
            [("__getitem__", "t")] = C.ListGetItem,
            [("_infer_size", "")] = C.ListBroadcast,
            [("_set_item", "t")] = C.ListSetItem,
            [("_size_if_not_equal", "")] = C.ListDifferentSize,
            [("add", "t")] = C.ListConcat,
            [("add_", "t")] = C.ListConcatInPlace,
            [("append", "t")] = C.ListAppend,
            [("clear", "t")] = C.ListClear,
            [("copy", "t")] = C.ListCopy,
            [("extend", "t")] = C.ListExtend,
            [("insert", "t")] = C.ListInsert,
            [("len", "any")] = C.ListLength,
            [("len", "t")] = C.ListLength,
            [("list", "t")] = C.ListCopy,
            [("mul", "left_t")] = C.ListRepeat,
            [("mul", "right_")] = C.ListRepeatRight,
            [("mul_", "t")] = C.ListRepeatInPlace,
            [("pop", "t")] = C.ListPop,
            [("reverse", "t")] = C.ListReverse,
            [("select", "t")] = C.ListGetItem,
            [("slice", "t")] = C.ListSlice,
            [("sort", "any")] = C.ListSortInPlace,
            [("sorted", "any")] = C.ListSort,
            [("sum", "complex")] = C.ListSum,
            [("remove", "str")] = C.ListRemove,
            [("sort", "str")] = C.ListSortInPlace,
            [("all", "bool")] = C.ListAll,
            [("any", "bool")] = C.ListAny,
            [("count", "bool")] = C.ListCount,
            [("eq", "bool_list")] = C.ListEqual,
            [("ne", "bool_list")] = C.ListNotEqual,
            [("index", "list_bool")] = C.ListIndex,
            [("remove", "bool")] = C.ListRemove,
            [("sort", "bool")] = C.ListSortInPlace,
            [("sorted", "bool")] = C.ListSort,
            [("sum", "bool")] = C.ListSum,
            [("all", "int")] = C.ListAll,
            [("any", "int")] = C.ListAny,
            [("count", "int")] = C.ListCount,
            [("eq", "int_list")] = C.ListEqual,
            [("ne", "int_list")] = C.ListNotEqual,
            [("index", "list_int")] = C.ListIndex,
            [("remove", "int")] = C.ListRemove,
            [("sort", "int")] = C.ListSortInPlace,
            [("sorted", "int")] = C.ListSort,
            [("sum", "int")] = C.ListSum,
            [("__contains__", "int_list")] = C.ListContains,
            [("all", "float")] = C.ListAll,
            [("any", "float")] = C.ListAny,
            [("count", "float")] = C.ListCount,
            [("eq", "float_list")] = C.ListEqual,
            [("ne", "float_list")] = C.ListNotEqual,
            [("index", "list_float")] = C.ListIndex,
            [("remove", "float")] = C.ListRemove,
            [("sort", "float")] = C.ListSortInPlace,
            [("sorted", "float")] = C.ListSort,
            [("sum", "float")] = C.ListSum,
            [("__contains__", "float_list")] = C.ListContains,
        };
        result.Add(("dict", ""), C.MapEmpty);
        foreach (string suffix in new[] { "bool", "int", "float", "complex", "str", "Tensor" })
        {
            result.Add(("Delete", "Dict_" + suffix), C.MapDelete);
            result.Add(("__contains__", suffix), C.MapContains);
            result.Add(("__getitem__", "Dict_" + suffix), C.MapAt);
            result.Add(("_set_item", suffix), C.MapSetItem);
            result.Add(("clear", suffix), C.MapClear);
            result.Add(("copy", "Dict_" + suffix), C.MapCopy);
            result.Add(("dict", "Dict_" + suffix), C.MapCopy);
            result.Add(("dict", suffix), C.MapCreate);
            result.Add(("get", suffix), C.MapGet);
            result.Add(("get", "default_" + suffix), C.MapGetOrDefault);
            result.Add(("items", suffix), C.MapItems);
            result.Add(("keys", suffix), C.MapKeys);
            result.Add(("len", "Dict_" + suffix), C.MapLength);
            result.Add(("pop", "Dict_" + suffix), C.MapPop);
            result.Add(("pop", "Dict_default_" + suffix), C.MapPopOrDefault);
            result.Add(("popitem", suffix), C.MapPopItem);
            result.Add(("setdefault", suffix), C.MapSetDefault);
            result.Add(("update", suffix), C.MapUpdate);
            result.Add(("values", suffix), C.MapValues);
        }
        result.Add(("count", "Tensor"), C.ListCount);
        result.Add(("eq", "Tensor_list"), C.ListEqual);
        result.Add(("ne", "Tensor_list"), C.ListNotEqual);
        result.Add(("index", "list_Tensor"), C.ListIndex);
        result.Add(("remove", "Tensor"), C.ListRemove);
        result.Add(("sort", "Tensor"), C.ListSortInPlace);
        result.Add(("sorted", "Tensor"), C.ListSort);
        return result.ToFrozenDictionary();
    }

    public static CollectionFunction? CollectionOperation(LibrarySchema schema)
    {
        if (schema is not { Dialect: "aten", Domain: "aten", Since: null, Deprecated: false, Outputs.Length: <= 1 } ||
            !Collections.TryGetValue((schema.Name, schema.Overload), out var function) ||
            !ReferenceEquals(schema, Resolve(schema.Name, schema.Overload))) return null;
        if (function == C.MapEmpty) return schema is { Inputs.Length: 0, Attributes.Length: 0, WritesState: false }
            ? function : null;
        if (!IsTensorMap(schema) && !IsTensorComparison(schema) &&
            schema is not { Inputs.Length: 0, Attributes.Length: >= 1 and <= 4 }) return null;
        bool writes = function is C.ListDelete or C.ListSetItem or C.ListConcatInPlace or C.ListAppend or
            C.ListClear or C.ListExtend or C.ListInsert or C.ListRepeatInPlace or C.ListPop or C.ListReverse or
            C.ListSortInPlace or C.ListRemove or C.MapDelete or C.MapSetItem or C.MapClear or C.MapPop or
            C.MapPopOrDefault or C.MapPopItem or C.MapSetDefault or C.MapUpdate;
        return schema.WritesState == writes ? function : null;
    }
}
