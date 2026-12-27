using Google.Protobuf;
using InfiniteGPU.Desktop.Services;
using InfiniteGPU.Desktop.Services.Inference;
using InfiniteGPU.Desktop.Services.Partitioning;
using Microsoft.ML.OnnxRuntime;
using Onnx;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed partial class BridgeParityTests
{
    private static void CheckExportSlices(string sample, ExecutionAdmission admission, byte[] graph,
        NamedOnnxValue[] feeds, IReadOnlyList<CompiledOnnxStage> stages)
    {
        foreach (var stage in stages)
        {
            var metadata = Parser.Deserialize(stage.ModelBytes).MetadataProps;
            Assert.Contains(metadata, v => v.Key == OnnxConstraints.Key);
            Assert.Equal(sample == "guards-affine", metadata.Any(v => v.Key == OnnxConstraints.RelationsKey));
        }
        var shape = feeds.Single(f => f.Name == "x").AsTensor<float>().Dimensions;
        int rows = shape[0];
        if (sample != "guards-singleton" && rows > 1)
            CompareGuardedRows(graph, feeds, rows > 3 ? 3 : 2);
        if (sample == "guards-affine")
        {
            int extent = 2 * shape[1] + 1;
            Assert.Equal(extent, feeds.Single(f => f.Name == "memory").AsTensor<float>().Dimensions[1]);
            int wrong = extent == 65 ? 64 : extent + 1;
            var changed = feeds.Select(f => f.Name == "memory"
                ? Input("memory", new float[rows * wrong * 3], rows, wrong, 3) : f).ToArray();
            Assert.Throws<ArgumentException>(() => admission.Verify(changed, default));
            Assert.Throws<ArgumentException>(() => Compiler.Compile(graph, changed, 1 << 28, 2));
            return;
        }

        // All sizes 1..8 are allowed. A ninth row must still be rejected in
        // a partition even if each microbatch would be inside the range.
        var oversized = new[] { Input("x", new float[9 * 2], 9, 2) };
        Assert.Throws<ArgumentException>(() => admission.Verify(oversized, default));
        Assert.Throws<NotSupportedException>(() => Compiler.Compile(graph, oversized, 1 << 28, 2, default, 3));
        if (sample != "guards-singleton" || rows != 3) return;
        Assert.Throws<NotSupportedException>(() => Compiler.Compile(graph, feeds, 1 << 28, 2, default, 2));

        // Repeat on the same program under the conventional name “batch”.
        // A 1+2 split would send a single row down a different branch.
        var renamed = Parser.Deserialize(graph);
        Rename(renamed.Graph);
        foreach (var item in renamed.MetadataProps.Where(v => v.Key == OnnxConstraints.Key))
            item.Value = item.Value.Replace("\"rows\"", "\"batch\"", StringComparison.Ordinal);
        byte[] alias = renamed.ToByteArray();
        Assert.Equal(2, Compiler.Compile(alias, feeds, 1 << 28, 2).Count);
        Assert.Throws<NotSupportedException>(() => Compiler.Compile(alias, feeds, 1 << 28, 2, default, 2));

        static void Rename(GraphProto body)
        {
            foreach (var port in body.Input.Concat(body.Output).Concat(body.ValueInfo))
            {
                if (port.Type?.TensorType?.Shape is not { } type) continue;
                foreach (var dimension in type.Dim)
                    if (dimension.DimParam == "rows") dimension.DimParam = "batch";
            }
            foreach (var attribute in body.Node.SelectMany(node => node.Attribute))
                if (attribute.G != null) Rename(attribute.G);
        }
    }

    private static void CompareGuardedRows(byte[] graph, NamedOnnxValue[] feeds, int batches)
    {
        var stages = Compiler.Compile(graph, feeds, 1 << 28, 2, default, batches);
        var reference = Inference.Run(graph, feeds)["scores"].AsTensor<float>().ToArray();
        var combined = new List<float>();
        for (int i = 0; i < batches; ++i)
        {
            var chunk = InferenceTensors.Slice(feeds, i, batches, stages[0].SliceInputNames).ToArray();
            var output = Inference.Compare(graph, stages, chunk);
            combined.AddRange(output["scores"].AsTensor<float>());
        }
        Assert.Equal(reference.Length, combined.Count);
        for (int i = 0; i < reference.Length; ++i)
            Assert.InRange(Math.Abs(reference[i] - combined[i]), 0, 1e-5f + 2e-5f * Math.Abs(reference[i]));
    }
}
