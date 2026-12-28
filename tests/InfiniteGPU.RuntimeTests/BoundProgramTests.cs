using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.Delegation;
using InfiniteGPU.Runtime.OnnxRuntime;
using Xunit;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class BoundProgramTests
{
    private static readonly TensorSpec Float = new(ScalarType.Float32, [1]);
    private static readonly RegionStep Twice = new(new TensorOperation(OperationKind.Add), [0, 0]);

    [Theory]
    [InlineData(RegionPhase.Inference)]
    [InlineData(RegionPhase.Forward)]
    [InlineData(RegionPhase.Backward)]
    public void SlicesRetainPhaseSourceAndDependencyRoles(RegionPhase phase)
    {
        var add = OperationCatalog.Standard.Onnx(new("", "Add", 18));
        var region = new Region([Float],
            [Twice with { SourceIndex = 42, Contract = add }, new(new TensorOperation(OperationKind.Sub), [1, 0])],
            [2], 128, inputRoles: [ValueRole.Parameter]) { Phase = phase };
        var program = region.DescribeProgram();
        Assert.Equal(phase, program.Phase);
        Assert.Equal(new[] { -2, 0, 1 }, program.Schedule.Producer);
        Assert.Equal(new[] { 1, 1, 2 }, program.Schedule.LastUse);
        Assert.Equal(new[] { 0, 0 }, program.Steps[0].Inputs.Select(value => value.Id));
        Assert.Equal(phase == RegionPhase.Backward ? ValueRole.Gradient : ValueRole.Output, program.Values[2].Role);

        var slices = new List<RegionProgram>();
        var planner = new RegionPlanner([new(OrtRegionBackend.Cpu(1), 1024, Estimate)]);
        var result = planner.Execute(region, [BitConverter.GetBytes(2.5f)], default, default);
        Assert.Equal(2.5f, BitConverter.ToSingle(Assert.Single(result.Tensors)));
        Assert.Equal(2, result.Placements.Length);
        Assert.Equal(2, slices.Count);
        Assert.Same(add, slices[0].Steps[0].Contract);
        Assert.Equal(42, slices[0].Steps[0].SourceIndex);
        Assert.Equal(1, slices[1].Steps[0].SourceIndex);
        Assert.Equal(ValueRole.Intermediate, slices[0].Values[^1].Role);
        Assert.Equal(ValueRole.Intermediate, slices[1].Values[0].Role);
        Assert.Equal(ValueRole.Parameter, slices[1].Values[1].Role);
        Assert.Equal(program.Values[2].Role, slices[1].Values[^1].Role);
        for (int i = 0; i < slices.Count; i++)
        {
            var original = program.StepsFor(result.Placements[i]);
            Assert.Equal(1, original.Length);
            Assert.Equal(original[0].SourceIndex, slices[i].Steps[0].SourceIndex);
            Assert.Same(original[0].Semantics, slices[i].Steps[0].Semantics);
        }

        RegionCost? Estimate(Region slice)
        {
            if (slice.Steps.Length != 1 || slice.Phase != phase) return null;
            slices.Add(slice.DescribeProgram());
            return new(1, 0, 0, 0, 0, 0);
        }
    }

    [Fact]
    public void FxPreservesListSignatureAndConstantRoleAndTheWirePreservesTypedSemantics()
    {
        string version = LibrarySchemas.Standard.TorchVersion;
        var origin = OperationCatalog.Standard.Aten(version, "aten._foreach_add.List")!;
        var call = new FxAtenCall("add", "Tensor", [0, 0], new()) { MapSource = origin.Schema };
        var fx = new FxRegion(1, 1, [new(FxOp.Aten, 0, Call: call), new(FxOp.Multiply, 1, Scalar: 3)], [2, 1]);
        var binding = new FxBinding(fx, [new(FxElementType.Float32, [1], BitConverter.GetBytes(4f))], 128, default);
        var fxProgram = binding.Program.DescribeProgram();
        Assert.Same(origin, fxProgram.Steps[0].Contract);
        Assert.Equal(ValueRole.Constant, fxProgram.Values[1].Role);
        Assert.Equal(-2, fxProgram.Values[1].Producer);
        Assert.Equal(new[] { 3, 2 }, fxProgram.Outputs);
        var wire = PortableRegionGraph.Compile(binding.Program, default);
        var remote = PortableRegionGraph.Read(wire, default).DescribeProgram();
        // Source-only contracts belong to the sender. A composite can lower to several ONNX nodes.
        Assert.Null(remote.Steps[0].Contract);
        Assert.Equal(fxProgram.Steps.Select(s => s.Semantics?.Kind), remote.Steps.Select(s => s.Semantics?.Kind));
        Assert.Equal(fxProgram.Steps.Select(s => s.Operator), remote.Steps.Select(s => s.Operator));
        Assert.Equal(fxProgram.Outputs.ToArray(), remote.Outputs.ToArray());
        var axis = Assert.Single(remote.Values[0].Shape!.Axes);
        Assert.Equal(1, axis.Size);
    }

    [Fact]
    public void RegistryKeepsTheResolutionRevisionAndTheSchedulerNeverHoistsState()
    {
        var key = OperatorKey.Onnx("", "Add", 14);
        var registry = new OperatorRegistry<string>([(key, "typed")]);
        Assert.Null(registry.Binding(key with { Version = 13 }));
        var registered = registry.Binding(key with { Version = 18 });
        Assert.Equal(key, registered?.Key);
        Assert.Equal("typed", registered?.Value);
        Assert.Null(registry.Binding(key with { Domain = "vendor" }));

        var state = new ProgramValue(0, "weight", 4, -2, ValueRole.Parameter, new(ScalarType.Float32, []),
            Storage: new("slice", 0, 4));
        var result = new ProgramValue(1, "sum", 4, 0, ValueRole.Intermediate);
        ProgramSchedule Apply(ProgramValue input, OperationContract? contract = null)
        {
            ProgramStep[] steps = [new(key, [input, input], [result], true)
                { Contract = contract, Semantics = Twice.Operation }];
            return ProgramSchedule.Analyze(steps, new[] { input, result }, 2, default);
        }
        Assert.Equal(0, Assert.Single(Apply(state).Order));
        foreach (var role in new[] { ValueRole.State, ValueRole.Gradient, ValueRole.Buffer, ValueRole.Input })
            Assert.Throws<InvalidOperationException>(() => Apply(state with { Role = role }));
        Assert.Throws<InvalidDataException>(() => Apply(state with { Bytes = 8 }));
        var mutation = OperationCatalog.Standard.Aten(LibrarySchemas.Standard.TorchVersion, "aten.add.out");
        Assert.Throws<InvalidOperationException>(() => Apply(state, mutation));
    }

    [Fact]
    public void InvalidRolesSourceAndPhaseCannotReachADevice()
    {
        Assert.Throws<InvalidDataException>(() => new Region([Float], [Twice], [1], 128, inputRoles: []));
        Assert.Throws<InvalidDataException>(() => new Region([Float], [Twice], [1], 128, inputRoles: [ValueRole.Output]));
        Assert.Throws<InvalidDataException>(() => new Region([Float], [Twice], [1], 128, inputRoles: [(ValueRole)99]));
        Assert.Throws<InvalidDataException>(() => new Region([Float], [Twice], [1], 128) { Phase = (RegionPhase)99 });
        Assert.Throws<InvalidDataException>(() => new Region([Float], [Twice with { SourceIndex = -2 }], [1], 128));
        var region = new Region([Float], [Twice], [1], 128);
        Assert.Throws<OperationCanceledException>(() => region.DescribeProgram(new(true)));
    }
}
