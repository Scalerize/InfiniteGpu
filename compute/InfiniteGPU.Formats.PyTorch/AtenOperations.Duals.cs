using System.Collections.Frozen;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Formats.PyTorch;

public enum DualTransform { Create, CopyPair, Primal, CopyPrimal, Unpack }

public static partial class AtenOperations
{
    private static readonly FrozenDictionary<(string Name, string Overload), DualTransform> Duals =
        new Dictionary<(string, string), DualTransform>
        {
            [("_make_dual", "")] = DualTransform.Create,
            [("_make_dual_copy", "")] = DualTransform.CopyPair,
            [("_make_dual_copy", "out")] = DualTransform.CopyPair,
            [("_fw_primal", "")] = DualTransform.Primal,
            [("_fw_primal_copy", "")] = DualTransform.CopyPrimal,
            [("_fw_primal_copy", "out")] = DualTransform.CopyPrimal,
            [("_unpack_dual", "")] = DualTransform.Unpack
        }.ToFrozenDictionary();

    public static IEnumerable<(string Name, string Overload)> DualSignatures => Duals.Keys;

    public static DualTransform? DualKind(LibrarySchema schema) =>
        schema is { Dialect: "aten", Domain: "aten", Since: null, Deprecated: false } &&
        Duals.TryGetValue((schema.Name, schema.Overload), out var operation) &&
        ReferenceEquals(schema, Resolve(schema.Name, schema.Overload)) ? operation : null;
}
