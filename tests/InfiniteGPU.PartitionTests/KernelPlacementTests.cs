using Google.Protobuf;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Desktop.Services.Partitioning;
using Onnx;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed class KernelPlacementTests
{
    private static readonly KernelProfileDto Extended =
        new(KernelProfileDto.Revision, KernelProfileDto.SpecializedShapes, 1 << 1) { CpuOnly = true };

    [Theory]
    [InlineData("requiresGpu", "true")]
    [InlineData("requiresNpu", "true")]
    [InlineData("videoMemoryBytes", "4096")]
    [InlineData("automatic", "false")]
    public void RequestCannotOverrideAutomaticPlacement(string field, string value)
    {
        string json = $$"""{"{{field}}":{{value}}}""";
        Assert.Throws<System.Text.Json.JsonException>(() =>
            System.Text.Json.JsonSerializer.Deserialize<TaskResourceRequirementsDto>(json, System.Text.Json.JsonSerializerOptions.Web));
    }

    [Theory]
    [InlineData(true, false, 0)]
    [InlineData(false, true, 0)]
    [InlineData(false, false, 1)]
    public void NeitherDirectNorCompiledWorkMayClaimACpuOnlyGraphOnAnAccelerator(bool gpu, bool npu, long video)
    {
        var request = new AssignedResourcesDto { RequiresGpu = gpu, RequiresNpu = npu, VideoMemoryBytes = video };
        Assert.True(request.ReservesAccelerator());
        Assert.False(request.CanPlaceInference(Extended));
        Assert.False(Extended.AllowsPlacement(gpu, npu, video));
        Assert.Throws<NotSupportedException>(() => KernelPlacement.VerifyGrant(Grant(Extended, request)));
        Assert.Throws<NotSupportedException>(() => KernelPlacement.VerifyGrant(Grant(Extended, new(), compiler: true)));
        // A missing hint or an intentionally weakened hint cannot bypass local inspection.
        foreach (var hint in new KernelProfileDto?[] { null, Extended with { CpuOnly = false } })
        {
            KernelPlacement.VerifyGrant(Grant(hint, request));
            foreach (var graph in new[] { Graph(26), Graph(22, nested: true) })
            {
                Assert.Throws<NotSupportedException>(() => KernelPlacement.Inspect(graph, request.ReservesAccelerator(), default));
                Assert.True(KernelPlacement.Inspect(graph, false, default)!.CpuOnly);
            }
        }
    }

    [Fact]
    public void CpuSourceRetainsItsAggregateMinimumWhenAFragmentUsesStandardOperators()
    {
        var assignment = new AssignedResourcesDto();
        Assert.False(assignment.ReservesAccelerator());
        Assert.True(assignment.CanPlaceInference(Extended));
        KernelPlacement.VerifyGrant(Grant(Extended, assignment));
        Assert.Null(KernelPlacement.Inspect(Graph(22), false, default));
        Assert.Equal(KernelRuntimeDto.Current.Profile, KernelPlacement.Inspect(Graph(22), true, default));
        var retained = KernelProfileDto.Merge(Extended, KernelPlacement.Inspect(Graph(22), false, default));
        Assert.Equal(Extended, retained);
        var captured = KernelProfileDto.ForCapture(new(KernelProfileDto.Revision, KernelProfileDto.BFloat16, 1 << 16));
        var required = KernelProfileDto.Merge(captured, KernelPlacement.Inspect(Graph(26), false, default));
        Assert.Equal(Extended with
        {
            Operators = Extended.Operators | captured.Operators,
            Types = Extended.Types | captured.Types
        }, required);
        Assert.Equal(required, KernelProfileDto.Merge(required, captured));
        Assert.Throws<ArgumentException>(() => KernelProfileDto.Merge(Extended with { Version = 0 }, captured));
        Assert.Throws<ArgumentException>(() => KernelProfileDto.Merge(Extended, captured with { Types = 1 << 8 }));
        Assert.Throws<ArgumentException>(() => KernelProfileDto.Merge(Extended, captured with { CpuOnly = true }));
        Assert.False(new AssignedResourcesDto { RequiresNpu = true, VideoMemoryBytes = 1 }.CanPlaceInference(null));
        Assert.Throws<OperationCanceledException>(() => KernelPlacement.Inspect(Graph(26), true, new CancellationToken(true)));
    }

    private static SubtaskDto Grant(KernelProfileDto? profile, AssignedResourcesDto request, bool compiler = false) =>
        new()
        {
            ResourceRequirements = request,
            ExecutionSpec = new()
            {
                KernelProfile = profile, RunMode = compiler ? "compile" : "inference",
                CompilerRequiresAccelerator = compiler
            }
        };

    private static byte[] Graph(long version, bool nested = false)
    {
        var model = Model();
        model.OpsetImport[0].Version = version;
        model.Graph.Input.Add(Tensor("x", 1, "batch", 3));
        model.Graph.Node.Add(Op("Identity", ["x"], "y"));
        model.Graph.Output.Add(Tensor("y", 1, "batch", 3));
        if (nested)
            model.Functions.Add(new FunctionProto
            {
                Node = { Op("DeformConv", ["x", "weights", "offset"], "z") }
            });
        return model.ToByteArray();
    }
}
