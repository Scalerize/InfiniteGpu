using System.Runtime.InteropServices;
using Google.Protobuf;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Desktop.Services;
using InfiniteGPU.Desktop.Services.Partitioning;
using Onnx;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed class ProjectionExchangeTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AdjacentInlineProductsNeedNoIntermediateGather(bool reduction)
    {
        var fixture = CollectiveFixture.Create(reduction);
        var stages = Compiler.CompileSource(fixture.Model, fixture.Inputs, fixture.Limit, null, 2, default, 1,
            null, null, tensorParallel: true).ToArray();
        Assert.Equal(5, stages.Length);
        Assert.All(stages[..2], producer => Assert.Equal(2, producer.OutputNames.Count));
        Assert.All(stages[2..4], stage =>
        {
            Assert.Equal([0, 1], stage.PredecessorIndices);
            Assert.Equal(2, stage.InputNames.Count);
            Assert.Equal(reduction ? "Add" : "Concat", ModelProto.Parser.ParseFrom(stage.ModelBytes).Graph.Node[0].OpType);
        });
        Assert.Equal([2, 3], stages[^1].PredecessorIndices);
        Assert.All(stages, stage => Assert.InRange(stage.EstimatedMemoryBytes, 1, fixture.Limit));
        Inference.Compare(fixture.Model, stages, fixture.Inputs, tolerance: 0);
    }

    [Theory]
    [InlineData(false, false)] // Partial products, then a different K split.
    [InlineData(true, true)]   // Columns to rows across unequal bands.
    [InlineData(true, false)]  // Aligned columns stay with their consumer.
    public void AdjacentProductsExchangeOnlyTheirUsefulBlocks(bool firstTransposed, bool changeAxis)
    {
        const int rows = 65, inner = 63, columns = 65, output = 63;
        var model = Model("two-products");
        var g = model.Graph;
        var files = new Dictionary<string, byte[]>();
        g.Input.Add(Tensor("x", 1, rows, inner));
        g.ValueInfo.Add(Tensor("hidden", 1, rows, columns));
        g.Output.Add(Tensor("y", 1, changeAxis ? columns : rows, output));
        var rng = new Random(13983);
        float[] Data(int n) => Enumerable.Range(0, n).Select(_ => rng.Next(-16, 17) / 64f).ToArray();
        void Matrix(string name, int a, int b)
        {
            var bytes = MemoryMarshal.AsBytes(Data(a * b).AsSpan()).ToArray();
            files.Add(name + ".bin", bytes);
            g.Initializer.Add(new TensorProto { Name = name, Dims = { a, b }, DataType = 1,
                RawData = ByteString.CopyFrom(bytes) });
        }
        void Product(string x, string w, string o, bool transA, bool transB, int size)
        {
            var bias = w + ".bias";
            g.Initializer.Add(new TensorProto { Name = bias, DataType = 1, Dims = { size },
                RawData = ByteString.CopyFrom(MemoryMarshal.AsBytes(Data(size).AsSpan())) });
            var op = Op("Gemm", [x, w, bias], o);
            op.Attribute.Add(new AttributeProto { Type = AttributeProto.Types.AttributeType.Int, Name = "transA", I = transA ? 1 : 0 });
            op.Attribute.Add(new AttributeProto { Type = AttributeProto.Types.AttributeType.Int, Name = "transB", I = transB ? 1 : 0 });
            g.Node.Add(op);
        }
        Matrix("w", firstTransposed ? columns : inner, firstTransposed ? inner : columns);
        Matrix("head", changeAxis ? rows : columns, output);
        Product("x", "w", "hidden", false, firstTransposed, columns);
        Product("hidden", "head", "y", changeAxis, false, output);
        var inputs = new[] { Input("x", Data(rows * inner), rows, inner) };
        byte[] source = model.ToByteArray();
        foreach (var weight in g.Initializer.Take(2))
        {
            weight.RawData = ByteString.Empty;
            weight.DataLocation = TensorProto.Types.DataLocation.External;
            weight.ExternalData.Add(new StringStringEntryProto { Key = "location", Value = weight.Name + ".bin" });
            weight.ExternalData.Add(new StringStringEntryProto { Key = "length", Value = files[weight.Name + ".bin"].Length.ToString() });
        }
        var lengths = files.ToDictionary(pair => pair.Key, pair => pair.Value.LongLength);
        var pc = new StageCapacityDto(2 << 20, 128L << 20);
        byte[] header = model.ToByteArray();
        var package = new OnnxPackageDto("test/weights", new string('b', 40), "model.onnx", header.Length, null, lengths.Values.Sum());
        var limits = new OnnxCompilationDto(12 << 10, 32, package, 1 << 20);
        foreach (int ranks in new[] { 4, 3, 2 })
        {
            var pcs = Enumerable.Repeat(pc, ranks).ToArray();
            var stages = Compiler.CompileSource(header, inputs, 0, null, ranks, default, 1,
                pcs, limits, lengths, tensorParallel: true).Select(Materialize).ToArray();
            Assert.Equal(2 * ranks + 1, stages.Length);
            Assert.All(stages[..ranks], s => Assert.Empty(s.PredecessorIndices));
            var consumers = stages[ranks..^1];
            Assert.All(consumers, s => Assert.Equal(firstTransposed && !changeAxis ? 1 : ranks, s.PredecessorIndices.Count));
            Assert.Equal((long)(firstTransposed ? 1 : ranks) * rows * columns * sizeof(float), consumers.Sum(s => s.TransferBytes));
            Assert.All(consumers, s => Assert.Equal(firstTransposed ? changeAxis ? 1 : 0 : ranks - 1,
                ModelProto.Parser.ParseFrom(s.ModelBytes).Graph.Node.Count(n => n.OpType is "Concat" or "Add")));
            Inference.Compare(source, stages, inputs, tolerance: 0);
        }

        CompiledOnnxStage Materialize(CompiledOnnxStage stage)
        {
            var (bytes, ranges) = PinnedOnnxPackage.Reserve(stage.ModelBytes, checked((int)stage.MaterializedBytes), default);
            foreach (var range in ranges)
            {
                var file = files[range.Location];
                for (int i = 0; i < range.Target.Length / range.Run; ++i)
                    file.AsSpan(checked((int)(range.Start + i * range.Stride)), range.Run)
                        .CopyTo(range.Target.Span[(i * range.Run)..]);
            }
            return stage with { ModelBytes = bytes };
        }
    }
}
