using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Onnx;

namespace InfiniteGPU.Desktop.Services.Partitioning;

/// <summary>ORT .NET inspects overridable inputs even if no feed replaces them.
/// Our signature already treats these weights as immutable. Keep the tensor itself
/// and remove only its redundant input declaration from the executable graph.</summary>
internal static class CompactInitializers
{
    internal static IEnumerable<ValueInfoProto>? RootInputs(ModelProto model, CancellationToken token)
    {
        var graph = model.Graph;
        if (model.IrVersion < 4 || graph.Input.Count == 0 ||
            graph.Initializer.Count == 0 && graph.SparseInitializer.Count == 0) return null;

        bool compactInput = graph.Input.Any(port => LowPrecision.IsInternal(port.Type?.TensorType?.ElemType ?? 0));
        Dictionary<string, ValueInfoProto>? ports = null;
        HashSet<string>? fixedNames = null;
        Dictionary<string, long>? symbols = null;
        foreach (var weight in graph.Initializer) Check(weight, weight.Dims);
        foreach (var sparse in graph.SparseInitializer) Check(sparse.Values, sparse.Dims);
        return fixedNames is { } hidden ? graph.Input.Where(port => !hidden.Contains(port.Name)) : null;

        void Check(TensorProto tensor, IReadOnlyList<long> shape)
        {
            token.ThrowIfCancellationRequested();
            if (!compactInput && !LowPrecision.IsInternal(tensor.DataType)) return;
            if (ports == null)
            {
                ports = new(StringComparer.Ordinal);
                foreach (var port in graph.Input)
                    if (!ports.TryAdd(port.Name, port)) throw new InvalidDataException("A graph input is duplicated.");
            }
            if (!ports.TryGetValue(tensor.Name, out var input)) return;
            int declared = input.Type?.TensorType?.ElemType ?? 0;
            if (!LowPrecision.IsInternal(tensor.DataType) && !LowPrecision.IsInternal(declared)) return;
            if (declared != tensor.DataType || shape.Count > TensorLayout.MaxRank ||
                !(fixedNames ??= new(StringComparer.Ordinal)).Add(tensor.Name))
                throw new InvalidDataException("A compact initializer conflicts with its input declaration.");
            try
            {
                var layout = new TensorLayout(tensor.DataType, shape.ToArray());
                _ = TensorLayout.Elements(layout.Dimensions);
                TensorLayout.Bind(input, layout, symbols ??= new(StringComparer.Ordinal));
            }
            catch (ArgumentException error)
            {
                throw new InvalidDataException("A compact initializer disagrees with its declared shape.", error);
            }
        }
    }
}
