using System.Globalization;
using System.Runtime.InteropServices;
using Google.Protobuf;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Desktop.Services;
using InfiniteGPU.Desktop.Services.Partitioning;
using InfiniteGPU.TrainingTests;
using Onnx;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

/// <summary>Exercise the projection and stage materialization contracts with frozen
/// synthetic gradient programs. No external weight file or service is required.</summary>
public sealed class PinnedGradientTests
{
    [BridgeParityTests.BridgeTheory]
    [InlineData("sgd-shared")]
    [InlineData("sgd-shared-scalar")]
    [InlineData("sgd-ordered")]
    public void ReplanningUsesOnlyRangesOfTheCurrentParameterVersion(string fixture)
    {
        string path = Path.Combine(Environment.GetEnvironmentVariable("INFINITEGPU_BRIDGE_FIXTURES")!, fixture);
        var data = new SgdFixture(path);
        var feeds = data.Inputs.Concat(data.Targets).ToArray();
        Assert.Equal(4, data.Reference.Length);
        const int limit = 64 << 20;
        StageCapacityDto[] pcs = [new(limit, 1 << 30), new(limit / 2, 1 << 30)];
        for (int step = 0; step < data.Reference.Length; ++step)
        {
            bool tensor = step is 1 or 2;
            var model = ModelProto.Parser.ParseFrom(data.Graph);
            foreach (var p in data.Parameters)
            {
                var t = model.Graph.Initializer.Single(t => t.Name == p.Name);
                t.FloatData.Clear();
                t.RawData = ByteString.CopyFrom(MemoryMarshal.AsBytes(p.Values.AsSpan()));
                model.Graph.Input.Remove(model.Graph.Input.Single(v => v.Name == p.Name));
            }
            byte[] baseline = model.ToByteArray();
            using var storage = new MemoryStream();
            storage.Write(new byte[19]);
            foreach (var weight in model.Graph.Initializer.Where(t => t.Dims.Count >= 2 && !t.RawData.IsEmpty))
            {
                long first = storage.Position;
                storage.Write(weight.RawData.Span);
                weight.RawData = ByteString.Empty;
                weight.DataLocation = TensorProto.Types.DataLocation.External;
                weight.ExternalData.Add(new StringStringEntryProto { Key = "location", Value = "state.bin" });
                weight.ExternalData.Add(new StringStringEntryProto { Key = "offset", Value = first.ToString(CultureInfo.InvariantCulture) });
                weight.ExternalData.Add(new StringStringEntryProto { Key = "length", Value = (storage.Position - first).ToString(CultureInfo.InvariantCulture) });
            }
            Assert.True(storage.Length > 19);
            byte[] header = model.ToByteArray();
            var package = new OnnxPackageDto("test/weights", new string((char)('a' + step), 40),
                "model.onnx", header.Length, null, storage.Length);
            var spec = new OnnxCompilationDto(limit, 16, package, limit);
            var files = new Dictionary<string, long> { ["state.bin"] = storage.Length };
            CompiledOnnxStage[] Compile(int count) => Compiler.CompileSource(header, feeds, limit, null, step == 0 ? 3 : 2,
                default, count, pcs, spec, files, tensorParallel: tensor, canReplicateInputs: true).ToArray();
            // Scalar means and parameter adjoints are not outputs to concatenate.
            Assert.Throws<NotSupportedException>(() => Compile(3));
            var plan = Compile(1);
            if (tensor) Assert.Contains(plan, stage => stage.PredecessorIndices.Count >= 2);
            var expanded = new List<CompiledOnnxStage>();
            int received = 0;
            foreach (var stage in plan)
            {
                var (bytes, ranges) = PinnedOnnxPackage.Reserve(stage.ModelBytes, checked((int)stage.MaterializedBytes), default);
                foreach (var segment in ranges)
                {
                    Assert.Equal("state.bin", segment.Location);
                    Assert.InRange(segment.Start, 19, storage.Length - segment.Run);
                    long position = segment.Start;
                    for (int start = 0; start < segment.Target.Length; start += segment.Run, position += segment.Stride)
                    {
                        storage.Position = position;
                        storage.ReadExactly(segment.Target.Span.Slice(start, segment.Run));
                        received += segment.Run;
                    }
                }
                expanded.Add(stage with { ModelBytes = bytes });
            }
            Assert.True(received >= storage.Length - 19);
            var outputs = Inference.Compare(baseline, expanded, feeds);
            var reference = data.Reference[step];
            Assert.InRange(Math.Abs(outputs[data.Loss].AsTensor<float>().GetValue(0) - reference.Loss), 0, 2e-5);
            int i = 0;
            foreach (var p in data.Parameters)
            {
                var gradient = outputs[p.Gradient].AsTensor<float>();
                for (int j = 0; j < p.Values.Length; ++j, ++i)
                {
                    Assert.InRange(Math.Abs(gradient.GetValue(j) - reference.Gradients[i]), 0, 2e-5f);
                    p.Values[j] -= 0.02f * gradient.GetValue(j);
                    Assert.InRange(Math.Abs(p.Values[j] - reference.After[i]), 0, 2e-6f);
                }
            }
            Assert.Equal(reference.After.Length, i);
        }
    }
}
