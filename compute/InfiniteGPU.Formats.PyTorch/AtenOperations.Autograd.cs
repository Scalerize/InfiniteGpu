using System.Collections.Frozen;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Formats.PyTorch;

public enum GradientAction
{
    SetTrainable, Retain, ReadContext, Differentiate, Accumulate, AccumulateList, AccumulateInputs
}

public static partial class AtenOperations
{
    private static readonly FrozenDictionary<(string Name, string Overload), GradientAction> Autograd =
        new Dictionary<(string, string), GradientAction>
        {
            [("requires_grad_", "")] = GradientAction.SetTrainable,
            [("retain_grad", "")] = GradientAction.Retain,
            [("get_gradients", "")] = GradientAction.ReadContext,
            [("grad", "")] = GradientAction.Differentiate,
            [("backward", "")] = GradientAction.Accumulate,
            [("backward", "TensorList")] = GradientAction.AccumulateList,
            [("_backward", "")] = GradientAction.AccumulateInputs
        }.ToFrozenDictionary();

    public static IEnumerable<(string Name, string Overload)> AutogradSignatures => Autograd.Keys;

    public static GradientAction? GradientKind(LibrarySchema schema) =>
        schema is { Dialect: "aten", Domain: "aten", Since: null, Deprecated: false } &&
        Autograd.TryGetValue((schema.Name, schema.Overload), out var action) &&
        ReferenceEquals(schema, Resolve(schema.Name, schema.Overload)) ? action : null;
}
