using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Contracts.Models;
using TensorRegion = InfiniteGPU.Runtime.TensorRegion;
using global::Onnx;

namespace InfiniteGPU.Formats.Onnx.Graph;

/// <summary>Recognize a complete graph the accelerator-capable runtime can execute.
/// A newer import alone must not pin a dense projection to the CPU extension.</summary>
internal static class DesktopProgram
{
    internal static ModelProto Prepare(ModelProto source, CancellationToken token, long memoryBytes = long.MaxValue)
    {
        token.ThrowIfCancellationRequested();
        if (source.OpsetImport is not [{ Domain: "", Version: 26 } import] ||
            source.IrVersion is < 4 or > 13 || source.Functions.Count != 0 || source.TrainingInfo.Count != 0 ||
            source.Graph is not { Node.Count: > 0, SparseInitializer.Count: 0 } graph ||
            !graph.Node.Any(n => GraphArithmetic.Measured(n.OpType) || n.OpType == "CumProd") ||
            graph.Input.Any(p => !Dense(p)) || graph.Output.Any(p => !Dense(p)) ||
            graph.ValueInfo.Any(p => !Dense(p)) || graph.Initializer.Any(t => !Portable(t.DataType))) return source;

        try
        {
            var schemas = LibrarySchemas.Standard;
            bool needsProgram = false;
            foreach (var node in graph.Node)
            {
                token.ThrowIfCancellationRequested();
                if (node.Domain != "" || node.Attribute.Any(a => a.G != null || a.Graphs.Count != 0 ||
                    a.T != null && !Portable(a.T.DataType) || a.Tensors.Count != 0 || a.SparseTensor != null ||
                    a.SparseTensors.Count != 0 || a.RefAttrName.Length != 0)) return source;
                var key = OperatorKey.Onnx("", node.OpType, import.Version);
                if (schemas.Onnx(key) is not { Deprecated: false, WritesState: false } schema ||
                    node.Attribute.Any(a => !schema.Attributes.Any(rule => a.Name == rule.Name))) return source;
                schema.CheckCall(node.Input, node.Output, node.Attribute.Select(a => a.Name));
                if (ReferenceEquals(schema, schemas.Onnx(key with { Version = KernelRuntimeDto.DesktopOpset })))
                    continue;
                if (node.OpType != "CumProd") return source;
                needsProgram = true;
            }

            // Do not change the IR version. Reuse weights by reference only if every active operator
            // has the exact same versioned schema. Changes to types, defaults or attributes veto this path.
            if (!needsProgram)
            {
                var compatible = OnnxGraph.CreateHeader(source);
                compatible.OpsetImport[0] = import.Clone();
                compatible.OpsetImport[0].Version = KernelRuntimeDto.DesktopOpset;
                compatible.Graph = graph;
                return GraphRequirements.Inspect(compatible)?.CpuOnly == true ? source : compatible;
            }
            return Compile(source, token, memoryBytes) ?? source;
        }
        catch (Exception error) when (error is InvalidDataException or InvalidOperationException or
            NotSupportedException or ArgumentException or OverflowException or KeyNotFoundException or
            InsufficientMemoryException)
        {
            return source;
        }
    }

    private static bool Dense(ValueInfoProto value) =>
        value.Type?.TensorType is { } tensor && Portable(tensor.ElemType);
    private static bool Portable(int type) => type is 1 or 6 or 7 or 9;

    private static ModelProto? Compile(ModelProto source, CancellationToken token, long memoryBytes)
    {
        // A new operator needs a real implementation, never just a different import. Rebuild only
        // fixed, checked dense programs whose inputs need no value-dependent preflight.
        if (source.MetadataProps.Count != 0 || source.Graph.Node.Count > TensorRegion.MaximumSteps ||
            source.Graph.Initializer.Any(t => t.ExternalData.Count > 0 || t.Segment != null) ||
            source.Graph.Input.Concat(source.Graph.Output).Any(p =>
                p.Type.TensorType.Shape == null || p.Type.TensorType.Shape.Dim.Any(d => d.DimValue <= 0))) return null;
        var graph = new OnnxGraph(source, new Dictionary<string, TensorLayout>(), new(null), token, originalModel: source);
        if (graph.HasVariableSize || RegionBinding.TryBind(graph, int.MaxValue, token) is not { } binding ||
            binding.Program.RequiresInputValidation) return null;
        var emitted = RegionExecutable.Build(graph, binding, token);
        if (emitted == null || emitted.OpsetImport.Any(i => i.Domain.Length > 0 || i.Version > KernelRuntimeDto.DesktopOpset)
            || GraphRequirements.Inspect(emitted)?.CpuOnly == true) return null;
        // The extra operands of a lowered operator can cost more memory than the native CPU
        // kernel. Make the decision before binding a runtime or accepting any user feeds.
        if (emitted.Graph.Node.Count > TensorRegion.MaximumSteps) return null;
        long wireBytes = emitted.CalculateSize();
        if (wireBytes * 2 > memoryBytes) return null;
        var program = new OnnxGraph(emitted, new Dictionary<string, TensorLayout>(), new(null), token, originalModel: emitted);
        if (program.HasVariableSize) return null;
        var window = new StageWindow(program);
        window.Measure(0, program.Nodes.Length);
        window.IncludeOriginalFeeds();
        return window.RequiredFor(wireBytes) <= memoryBytes ? emitted : null;
    }
}
