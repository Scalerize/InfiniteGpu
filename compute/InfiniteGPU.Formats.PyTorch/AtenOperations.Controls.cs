using System.Collections.Frozen;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Formats.PyTorch;

public static partial class AtenOperations
{
    private static readonly FrozenDictionary<(string Name, string Overload), ModelControl> Controls =
        new Dictionary<(string, string), ModelControl>
        {
            [("Generator", "")] = ModelControl.CreateGenerator,
            [("initial_seed", "")] = ModelControl.InitialSeed,
            [("manual_seed", "generator")] = ModelControl.ResetGenerator,
            [("manual_seed", "")] = ModelControl.ResetDefault,
            [("seed", "")] = ModelControl.NewSeed,
            [("set_grad_enabled", "")] = ModelControl.SetGradientMode
        }.ToFrozenDictionary();

    public static IEnumerable<(string Name, string Overload)> ControlSignatures => Controls.Keys;

    public static ModelControl? ControlKind(LibrarySchema schema) =>
        schema is { Dialect: "aten", Domain: "aten", Since: null, Deprecated: false, Inputs.Length: 0 } &&
        Controls.TryGetValue((schema.Name, schema.Overload), out var command) &&
        ReferenceEquals(schema, Resolve(schema.Name, schema.Overload)) ? command : null;
}
