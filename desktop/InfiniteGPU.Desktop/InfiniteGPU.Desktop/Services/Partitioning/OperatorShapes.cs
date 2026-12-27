using System;
using System.Collections.Generic;
using System.Linq;
using InfiniteGPU.Compute.Operators;
using Onnx;

namespace InfiniteGPU.Desktop.Services.Partitioning;

internal readonly record struct ShapeCall(OperatorKey Key, NodeProto Node, TensorLayout?[] Inputs)
{
    // Available to cost rules after shape inference. If port zero was omitted,
    // later outputs cannot stand in for it.
    internal TensorLayout? PrimaryOutput { get; init; }
    internal TensorLayout Input(int i) => (uint)i < Inputs.Length && Inputs[i] is { } input ? input :
        throw new InvalidOperationException("Missing tensor for ONNX shape inference.");
    internal bool Has(int i) => (uint)i < Inputs.Length && Inputs[i].HasValue;
}

internal delegate TensorLayout ShapeRule(in ShapeCall call, int index, TensorLayout? declaration);
internal readonly record struct OperatorCost(long WorkspaceBytes, double Work);
internal sealed record ShapeBinding(ShapeRule Output, Func<ShapeCall, OperatorCost>? Estimate = null,
    bool VariableCardinality = false);

/// <summary>One lookup per node, shared by every output. Rules are pure metadata functions:
/// they cannot load a runtime or execute any supplied code during planning.</summary>
internal sealed class OperatorShapes
{
    internal static OperatorShapes Standard { get; } = new(ShapeInference.Rules(), kernels:
        ShapeInference.BoundedKernels().Concat(ShapeInference.NumericKernels)
            .Concat(ShapeInference.IntegerProducts()).Concat(ShapeInference.SpectralKernels())
            .Concat(ShapeInference.LowPrecisionKernels())
            .Append(ShapeInference.DecodeImage));
    private static readonly ShapeBinding Opaque = new(Default);
    private readonly OperatorRegistry<ShapeBinding> _bindings;
    private readonly OperatorShapes? _fallback;

    internal OperatorShapes(IEnumerable<(OperatorKey, ShapeRule)> rules, OperatorShapes? fallback = null,
        IEnumerable<(OperatorKey, ShapeBinding)>? kernels = null)
    {
        _bindings = new(rules.Select(rule => (rule.Item1, new ShapeBinding(rule.Item2))).Concat(kernels ?? []));
        _fallback = fallback;
    }

    internal ShapeBinding Bind(OperatorKey key) => _bindings.Find(key) ?? _fallback?.Bind(key) ?? Opaque;
    internal ShapeRule Resolve(OperatorKey key) => Bind(key).Output;

    private static TensorLayout Default(in ShapeCall call, int index, TensorLayout? declaration) =>
        ShapeInference.Output(call.Node, call.Inputs, index, declaration);
}

internal static partial class ShapeInference
{
    internal static IEnumerable<(OperatorKey, ShapeRule)> Rules()
    {
        yield return (new("", "Einsum", 12), Einsum);
        yield return (new("", "ScatterElements", 11), ScatterElements);
        yield return (new("", "ConvTranspose", 1), TransposedConvolution);
        yield return (new("", "DepthToSpace", 1), SpaceDepth);
        yield return (new("", "SpaceToDepth", 1), SpaceDepth);
        yield return (new("", "GridSample", 16), GridSample);
        foreach (var name in new[] { "LSTM", "GRU", "RNN" })
            yield return (new("", name, 1), Recurrent);

        foreach (var item in FusionRules()) yield return item;
    }
}
