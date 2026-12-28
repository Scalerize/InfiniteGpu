using System.Runtime.InteropServices;
using Google.Protobuf;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using Microsoft.ML.OnnxRuntime;
using Onnx;
using Xunit;
using Attr = Onnx.AttributeProto.Types.AttributeType;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class CacheUpdateTests
{
    internal static void Source(ModelProto model, CacheUpdate update)
    {
        var graph = model.Graph;
        graph.Node.Clear();
        graph.Initializer.Clear();
        graph.Node.Add(new NodeProto
        {
            OpType = "TensorScatter", Input = { graph.Input.Select(x => x.Name) }, Output = { graph.Output[0].Name },
            Attribute =
            {
                new AttributeProto { Name = "axis", Type = Attr.Int, I = update.Axis },
                new AttributeProto { Name = "mode", Type = Attr.String,
                    S = ByteString.CopyFromUtf8(update.Circular ? "circular" : "linear") }
            }
        });
    }

    // Desktop ORT 1.24 lacks TensorScatter. Test this specific [batch, capacity, channels]
    // fixture with explicit (row, column) tuples in ScatterND. The production graph uses
    // broadcast ScatterElements. IsolationTests also checks the native operator on ORT 1.32.
    internal static byte[] Reference(ModelProto original, Region program, byte[][] data, SessionOptions options)
    {
        try { return OnnxRevisionTests.RunOriginal(original, program, data, options); }
        catch (OnnxRuntimeException e) when (e.Message.StartsWith(
            "[ErrorCode:NotImplemented] Could not find an implementation for TensorScatter", StringComparison.Ordinal))
        {
            var graph = original.Clone();
            var node = Assert.Single(graph.Graph.Node);
            Assert.Equal("TensorScatter", node.OpType);
            var update = Assert.IsType<CacheUpdate>(program.Steps[0].Operation);
            Assert.Equal(1, update.Axis);
            var shape = program.Values[0].Dimensions;
            Assert.Equal(3, shape.Length);
            long count = program.Values[1].Dimensions[1];
            var tuples = new TensorProto { Name = "coordinates", Dims = { shape[0], count, 2 }, DataType = 7 };
            for (int batch = 0; batch < shape[0]; ++batch)
            {
                long first = update.Positioned ? MemoryMarshal.Cast<byte, long>(data[2])[batch] : 0;
                for (int i = 0; i < count; ++i)
                {
                    tuples.Int64Data.Add(batch);
                    tuples.Int64Data.Add(update.Circular ? (first % shape[1] + i) % shape[1] : first + i);
                }
            }
            graph.Graph.Initializer.Add(tuples);
            node.OpType = "ScatterND";
            node.Attribute.Clear();
            if (update.Positioned) node.Input.RemoveAt(2);
            node.Input.Insert(1, tuples.Name);
            return OnnxRevisionTests.RunOriginal(graph, program, data, options);
        }
    }

    [Fact]
    public void LiveStartPositionsAreBoundedForEveryInvocation()
    {
        var cache = new TensorSpec(ScalarType.Float32, [2, 2, 5, 2]);
        var write = new TensorSpec(ScalarType.Float32, [2, 2, 2, 2]);
        var positions = new TensorSpec(ScalarType.Int64, [2]);
        var op = new CacheUpdate(2, true);
        Region Build(long budget) => new([cache, write, positions], [new(op, [0, 1, 2])], [3], budget);
        var region = Build(1 << 20);
        Assert.True(region.RequiresInputValidation);
        Assert.Throws<InvalidDataException>(() => Build(region.TensorBytes - 1));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(op, [write, cache, positions]));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(op, [cache, write, new(ScalarType.Int64, [1])]));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(op, [cache, write, new(ScalarType.Int32, [2])]));
        byte[][] data = [new byte[cache.Bytes], new byte[write.Bytes], new byte[positions.Bytes]];
        region.ValidateIndexedInputs(data, default);
        Assert.Throws<OperationCanceledException>(() => region.ValidateIndexedInputs(data, new CancellationToken(true)));
        foreach (long invalid in new[] { -1L, 4L, long.MaxValue })
        {
            MemoryMarshal.Cast<byte, long>(data[2])[1] = invalid;
            Assert.Throws<InvalidDataException>(() => region.ValidateIndexedInputs(data, default));
        }
    }

    [Fact]
    public void PrefillAndDecodeWriteDifferentRowsAndWrapWithoutOverflow()
    {
        var runtime = new RegionRuntime([OrtRegionBackend.Cpu(1)]);
        using var options = new SessionOptions { IntraOpNumThreads = 1, InterOpNumThreads = 1 };
        var probes = ProbeKind.All().Where(p => p.Operation == OperationKind.TensorScatter).ToArray();
        Assert.Equal(4, probes.Length);
        foreach (var key in probes)
        {
            var probe = new CalibrationProbe(key, 3);
            var region = probe.Program;
            var (data, expected) = probe.Data(2);
            var step = Assert.Single(region.Steps);
            Assert.Equal(key, ProbeKind.Of(region, step));
            var operation = Assert.IsType<CacheUpdate>(step.Operation);
            var original = RegionModel.Build(region, default);
            original.OpsetImport[0].Version = 24;
            Source(original, operation);
            Assert.Equal(operation, OnnxOperations.Normalize(Assert.Single(original.Graph.Node), 24, 3));
            Assert.Equal(expected, Reference(original, region, data, options));
            Assert.Equal(expected, Assert.Single(runtime.Execute(region, data, default, default).Tensors));
            if (operation is { Circular: true, Positioned: true })
            {
                MemoryMarshal.Cast<byte, long>(data[2])[0] = long.MaxValue;
                var wrapped = data[0].ToArray();
                for (int batch = 0; batch < 3; ++batch)
                    for (int i = 0; i < 2; ++i)
                    {
                        int column = ((batch == 0 ? 2 : 4) + i) % 5;
                        data[1].AsSpan((batch * 2 + i) * 8, 8).CopyTo(wrapped.AsSpan((batch * 5 + column) * 8));
                    }
                Assert.Equal(wrapped, Assert.Single(runtime.Execute(region, data, default, default).Tensors));
            }
        }
    }
}
