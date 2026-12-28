using Google.Protobuf;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.Delegation;
using Onnx;
using Xunit;
using TensorRegion = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class PortableProgramTests
{
    [Fact]
    public void EveryCalibrationProgramPreservesItsTypedStepsAndResolvedValues()
    {
        int count = 0;
        var errors = new List<string>();
        var report = new List<string> { "Operator\tType\tOutput\tSteps\tBytes\tStatus" };
        foreach (var key in ProbeKind.All())
        {
            string label = $"{key.Operation}\t{key.Type}\t{key.Output}";
            try
            {
                var program = new CalibrationProbe(key, 8).Program;
                string row = $"{label}\t{program.Steps.Length}\t{program.TensorBytes}";
                if (!RegionProgramLimits.Fits(RegionWork.Estimate(program), program.TensorBytes, program.Steps.Length))
                {
                    Assert.Throws<InvalidDataException>(() => PortableRegionGraph.Compile(program));
                    report.Add(row + "\tBudget");
                    continue;
                }
                var restored = PortableRoundTrip.Check(program);
                Assert.Equal(ProbeKind.Of(program, program.Steps[0]), ProbeKind.Of(restored, restored.Steps[0]));
                foreach (int slot in restored.Outputs)
                {
                    var value = restored.Values[slot];
                    if (value.VariableAxis is not int axis) continue;
                    long[] dims = value.Dimensions.ToArray();
                    var maximum = PortableRegionGraph.Header(value);
                    Assert.Equal(maximum, PortableRegionGraph.Header(value, dims));
                    dims[axis]++;
                    Assert.Throws<InvalidDataException>(() => PortableRegionGraph.Header(value, dims));
                    dims[axis] = 0;
                    var empty = PortableRegionGraph.Header(value, dims);
                    Assert.Equal(empty.Length, RegionPackage.OutputLength(value, empty));
                    Assert.Equal(maximum.Length + value.Bytes, RegionPackage.OutputLength(value, maximum));
                    Assert.Throws<InvalidDataException>(() => RegionPackage.OutputLength(value, maximum.AsSpan(0, maximum.Length - 1)));
                    Assert.True(empty.Length <= maximum.Length);
                    Assert.Equal(dims, RegionPackage.ResolveVariable(value, empty).Shape.ToArray());
                }
                report.Add(row + "\tPassed");
                count++;
            }
            catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
            {
                report.Add(label + "\t-\t-\t" + ex.GetType().Name);
                errors.Add($"{label} {ex}");
            }
        }
        if (Environment.GetEnvironmentVariable("INFINITEGPU_PHONE_INVENTORY") is { Length: > 0 } path)
        {
            File.WriteAllLines(path, report);
            File.WriteAllLines(path + ".errors", errors);
        }
        Assert.True(errors.Count == 0, $"{errors.Count} programs failed. {string.Join(Environment.NewLine, errors.Take(4))}");
        Assert.True(count > 0);
    }

    [Fact]
    public void EnvelopeAndTypedStepsMustDescribeTheSameProgram()
    {
        var program = new CalibrationProbe(new(OperationKind.Add, ScalarType.Float32), 8).Program;
        byte[] wire = PortableRegionGraph.Compile(program);
        var model = ModelProto.Parser.ParseFrom(wire);
        var property = Assert.Single(Assert.Single(model.Graph.Node).Attribute);
        var payload = property.S.ToByteArray();
        Reject(model, m => m.Graph.Node[0].OpType = "Sub");
        Reject(model, m => m.Graph.Output[0].Type.TensorType.Shape.Dim[0].DimValue++);
        Reject(model, m => m.Graph.Input[0].Name = "alternate");
        Reject(model, m => m.MetadataProps.Add(new StringStringEntryProto { Key = "extra" }));
        Reject(model, m => m.OpsetImport[0].Version++);
        Reject(model, m => m.Graph.Node[0].Attribute.Clear());
        Reject(model, m => m.Graph.Node[0].Attribute.Add(property.Clone()));
        Reject(model, m => m.Graph.Node[0].Attribute[0].S = ByteString.Empty);
        Reject(model, m => m.Graph.Node[0].Attribute[0].S = ByteString.CopyFrom((byte[])[.. payload, 0]));
        Reject(model, m => m.Graph.Node[0].Attribute[0].S = ByteString.CopyFrom(payload.AsSpan(0, payload.Length - 1)));
        Reject(model, m => m.Graph.Node[0].Attribute[0].S = ByteString.CopyFrom((byte[])[255, 255, .. payload.AsSpan(2)]));
        Assert.Null(PortableRegionGraph.Describe(program, RegionModel.Compile(program, default)).PortableProfile);
        Assert.Throws<InvalidDataException>(() => PortableRegionGraph.Read(wire[..^1]));
        Assert.Throws<InvalidDataException>(() => PortableRegionGraph.Read(new byte[PortableRegionGraph.MaximumGraphBytes + 1]));
        using var source = new CancellationTokenSource();
        source.Cancel();
        Assert.Throws<OperationCanceledException>(() => PortableRegionGraph.Read(wire, source.Token));
        Assert.Throws<OperationCanceledException>(() => PortableRegionGraph.Compile(program, source.Token));

        void Reject(ModelProto original, Action<ModelProto> change)
        {
            var copy = original.Clone();
            change(copy);
            var modified = copy.ToByteArray();
            Assert.Null(PortableRegionGraph.Describe(program, modified).PortableProfile);
            Assert.Throws<InvalidDataException>(() => PortableRegionGraph.Read(modified));
        }
    }
}

internal static class PortableRoundTrip
{
    internal static TensorRegion Check(TensorRegion program, byte[]? native = null)
    {
        byte[] wire = PortableRegionGraph.Compile(program);
        Assert.Equal(WorkerEngineProfileDto.PortableRegionProfile,
            PortableRegionGraph.Describe(program, wire).PortableProfile);
        var restored = PortableRegionGraph.Read(wire);
        Assert.Equal(program.Phase, restored.Phase);
        Assert.Equal(program.TensorBytes, restored.TensorBytes);
        Assert.Equal(program.InputCount, restored.InputCount);
        Assert.Equal(program.Outputs.ToArray(), restored.Outputs.ToArray());
        Assert.Equal(program.Steps.Length, restored.Steps.Length);
        Assert.Equal(RegionWork.Estimate(program), RegionWork.Estimate(restored));
        for (int i = 0; i < program.Steps.Length; i++)
        {
            var step = program.Steps[i];
            var copy = restored.Steps[i];
            Assert.Equal(step.Operation.GetType(), copy.Operation.GetType());
            Assert.Equal(step.Operation.Kind, copy.Operation.Kind);
            Assert.Equal(step.Inputs.ToArray(), copy.Inputs.ToArray());
        }
        for (int i = 0; i < program.Values.Length; i++) Assert.True(program.Values[i].Matches(restored.Values[i]));
        if (native != null)
        {
            Assert.Null(PortableRegionGraph.Describe(program, native).PortableProfile);
            Assert.True(native.AsSpan().SequenceEqual(RegionModel.Compile(restored, default)));
        }
        return restored;
    }
}
