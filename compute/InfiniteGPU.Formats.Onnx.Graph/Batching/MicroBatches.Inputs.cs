using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using InfiniteGPU.Contracts.Models;
using Dimension = global::Onnx.TensorShapeProto.Types.Dimension;

namespace InfiniteGPU.Formats.Onnx.Graph;

internal static partial class MicroBatches
{
    // A feed is sliced by its declared role, never because its observed length
    // happens to match the batch. Shared tensors must also pass the operator
    // proof, e.g. a [4,1] offset cannot be broadcast across a batch of four.
    internal static InputSet Inspect(OnnxGraph graph, IReadOnlyDictionary<string, TensorLayout> feeds,
        bool canReplicate, CapturedSgdDto? gradients = null, CancellationToken token = default,
        bool requireSampleAxis = false)
    {
        var sliced = new HashSet<string>(StringComparer.Ordinal);
        var (shared, inferred) = InputRoles(graph, requireSampleAxis || gradients != null);
        if (!canReplicate && shared.Count > 0) throw Unsupported();
        long samples = 0;
        string? symbol = null;
        foreach (var input in graph.Model.Graph.Input)
        {
            if (graph[input.Name].Producer != TensorEdge.GraphInput) continue;
            var dims = input.Type?.TensorType?.Shape?.Dim;
            if (dims == null || !feeds.TryGetValue(input.Name, out var value) ||
                dims.Count != value.Dimensions.Length) throw Unsupported();
            if (shared.Contains(input.Name)) continue;
            if (dims.Count == 0 || (inferred == null
                ? !TrainingInputAxes.IsBatch(dims[0].DimParam) : dims[0].DimParam != inferred)) throw Unsupported();
            if (value.Dimensions[0] <= 0 || symbol != null &&
                (dims[0].DimParam != symbol || value.Dimensions[0] != samples))
                throw Unsupported();
            symbol = dims[0].DimParam;
            samples = value.Dimensions[0];
            sliced.Add(input.Name);
        }
        if (symbol == null) throw Unsupported();
        if (sliced.Count != feeds.Count && (sliced.Count > StagePorts.MaximumCount ||
            sliced.Any(name => !ArtifactReference.ValidName(name))))
            throw new NotSupportedException("The selected ONNX batch inputs exceed the stage port limits.");
        if (gradients != null && !graph.Results.Select(output => output.Name)
            .SequenceEqual(gradients.Gradients.Prepend(gradients.Loss), StringComparer.Ordinal))
            throw Unsupported();
        Validate(graph, sliced, samples, gradients != null, token);
        return new InputSet(graph, feeds, sliced, symbol, samples, gradients != null);
    }

    private static (HashSet<string> Shared, string? Axis) InputRoles(OnnxGraph graph, bool training)
    {
        var declarations = graph.Model.Graph.Input.Where(i => graph[i.Name].Producer == TensorEdge.GraphInput)
            .Select(i => (i.Name, Shape: Symbols(i))).ToArray();
        // Keep the training definition of examples and all explicit batch axes.
        if (training || declarations.Any(p => p.Shape.Any(TrainingInputAxes.IsBatch)))
            return (TrainingInputAxes.SharedNames(declarations, requireSingleAxis: true), null);

        // A shared leading symbol on every public result identifies a candidate.
        // Trace must then prove independence, including every captured control,
        // on the original shape and the two possible sizes of a partial batch.
        string? candidate = null;
        foreach (var output in graph.Model.Graph.Output)
        {
            var shape = Symbols(output);
            if (shape.Length == 0 || string.IsNullOrWhiteSpace(shape[0]) ||
                candidate != null && shape[0] != candidate || shape.Skip(1).Contains(shape[0]))
                throw Unsupported();
            candidate = shape[0];
        }
        if (candidate == null) throw Unsupported();
        var shared = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (name, shape) in declarations)
        {
            if (shape.Any(s => s != null && string.IsNullOrWhiteSpace(s)) || shape.Skip(1).Contains(candidate))
                throw Unsupported();
            if (shape.Length == 0 || shape[0] != candidate) shared.Add(name);
        }
        return (shared, candidate);
    }

    internal static string?[] Symbols(global::Onnx.ValueInfoProto input) =>
        input.Type?.TensorType?.Shape?.Dim.Select(d =>
            d.ValueCase == Dimension.ValueOneofCase.DimValue ? null : d.DimParam).ToArray() ?? [string.Empty];

    internal sealed class InputSet(OnnxGraph source, IReadOnlyDictionary<string, TensorLayout> feeds,
        IReadOnlySet<string> sliced, string symbol, long samples, bool training)
    {
        internal long Samples => samples;
        internal string Symbol => symbol;
        // A null selector retains the previous, all-feeds contract, including
        // its submission digest. A subset is bound to the compiler's lease.
        internal string[]? SliceInputNames { get; } = sliced.Count == feeds.Count
            ? null : sliced.Order(StringComparer.Ordinal).ToArray();

        internal (OnnxGraph Graph, IReadOnlyDictionary<string, TensorLayout> Inputs) Partition(
            int count, CancellationToken token)
        {
            if (count < 2 || count > Maximum) throw new ArgumentOutOfRangeException(nameof(count));
            if (count > samples) throw Unsupported();
            if (samples % count != 0) ForRows(samples / count, token);
            return ForRows(1 + (samples - 1) / count, token);
        }

        internal (OnnxGraph, IReadOnlyDictionary<string, TensorLayout>) ForRows(long rows, CancellationToken token)
        {
            if (rows < 1 || rows > samples) throw Unsupported();
            var scaled = new Dictionary<string, TensorLayout>(feeds.Count, StringComparer.Ordinal);
            foreach (var (name, value) in feeds)
                scaled.Add(name, sliced.Contains(name)
                    ? value with { Dimensions = [rows, .. value.Dimensions[1..]], Integers = null, Reals = null }
                    : value);
            var graph = new OnnxGraph(source.Model, scaled, source.Weights.ForAnalysis(), token,
                originalModel: source.OriginalModel, schemas: source.Schemas, shapes: source.Shapes,
                mutableOutputs: source.MutableOutputs, target: source.Target);
            Validate(graph, sliced, rows, training, token);
            foreach (var output in graph.Results)
            {
                var full = source[output.Name].Layout;
                var part = output.Layout;
                if (training)
                {
                    if (part.ElementType != 1 || !part.Dimensions.AsSpan().SequenceEqual(full.Dimensions))
                        throw Unsupported();
                    continue;
                }
                if (part.ElementType != full.ElementType || part.Dimensions.Length == 0 ||
                    part.Dimensions[0] != rows || !part.Dimensions.AsSpan(1).SequenceEqual(full.Dimensions.AsSpan(1)))
                    throw Unsupported();
            }
            return (graph, scaled);
        }
    }
}
