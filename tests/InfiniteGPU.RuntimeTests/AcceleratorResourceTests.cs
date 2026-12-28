using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.Runtime;
using Xunit;
using static InfiniteGPU.Runtime.AcceleratorResource;

namespace InfiniteGPU.RuntimeTests;

// A recording owner checks command routing. It is not a hardware execution provider.
public sealed class AcceleratorResourceTests
{
    [Fact]
    public void SchemaIdentityAndOwnerAreMandatory()
    {
        var registered = new HashSet<AcceleratorResource>();
        foreach ((string name, string overload) in AtenOperations.ResourceSignatures)
        {
            var schema = AtenOperations.Resolve(name, overload)!;
            var command = AtenOperations.ResourceCommand(schema);
            Assert.NotNull(command);
            Assert.True(registered.Add(command.Value));
            Assert.Null(AtenOperations.ResourceCommand(schema with { }));
            Assert.Null(AtenOperations.AdapterName(schema));
        }
        Assert.Equal(Enum.GetValues<AcceleratorResource>().Length, registered.Count);
    }

    [Fact]
    public void CacheOperationsStayOnTheSelectedDevice()
    {
        var owner = new RecordingOwner();
        Assert.Equal(2L, AcceleratorResources.Plans(ReadPlanCount, 1, owner));
        Assert.Equal(16L, AcceleratorResources.Plans(ReadPlanCapacity, 1, owner));
        Assert.Throws<InvalidDataException>(() => AcceleratorResources.Plans(ClearPlans, 0, owner));
        Assert.Throws<InvalidDataException>(() => AcceleratorResources.Plans(ChangePlanCapacity, 1, owner, -1));
        Assert.Throws<InvalidDataException>(() => AcceleratorResources.Plans(ReadPlanCount, 1, owner, 1));
        Assert.Throws<OperationCanceledException>(() => AcceleratorResources.Plans(ClearPlans, 1, owner, token: new(true)));
        Assert.Equal(2, owner.Count);
        Assert.Null(AcceleratorResources.Plans(ChangePlanCapacity, 1, owner, 8));
        Assert.Equal(8, owner.Capacity);
        Assert.Null(AcceleratorResources.Plans(ClearPlans, 1, owner));
        Assert.Equal(0, owner.Count);
    }

    [Fact]
    public void MemoryTransfersPreserveAliasesOnlyWhenTheSourceIsAlreadySuitable()
    {
        var owner = new RecordingOwner();
        int? Execute(AcceleratorResource command, int input, int? other = null) =>
            AcceleratorResources.Apply(command, owner, input, other, 64);
        Assert.Equal(3, Execute(CudaTransfer, 1));
        Assert.Equal(3, Execute(CudaTransfer, 3));
        Assert.Equal(1, owner.Transfers);
        Assert.Equal(2, Execute(PinIfNeeded, 1));
        Assert.Equal(2, Execute(PinIfNeeded, 2));
        Assert.Equal(5, Execute(PinCopy, 2));
        Assert.Equal(2, Execute(PinInto, 1, 2));
        Assert.Equal(3, owner.Pins);
        Assert.Null(Execute(RecordStream, 3, 10));
        Assert.Null(Execute(PropagateXla, 4, 1));
        Assert.Throws<NotSupportedException>(() => Execute(RecordStream, 3, 11));
        Assert.Throws<NotSupportedException>(() => Execute(PropagateXla, 1, 4));
        Assert.Throws<InvalidDataException>(() => Execute(PinInto, 1, 3));
        Assert.Throws<InvalidDataException>(() => AcceleratorResources.Apply(CudaTransfer, owner, 1, null, 15));
        Assert.Throws<InvalidDataException>(() => Execute(CudaTransfer, 1, 3));
        Assert.Equal(1, owner.Recordings);
        Assert.Equal(1, owner.Propagations);
        owner.CurrentCudaDevice = null;
        owner.SupportsPinning = false;
        Assert.Throws<NotSupportedException>(() => Execute(CudaTransfer, 1));
        Assert.Throws<NotSupportedException>(() => Execute(PinCopy, 1));
        Assert.Equal(3, owner.Pins);
        Assert.Equal(1, owner.Transfers);
    }

    private sealed class RecordingOwner : ICudaPlanCache, IDeviceMemory<int>
    {
        public int Device => 1;
        public long Count { get; private set; } = 2;
        public long Capacity { get; set; } = 16;
        public void Clear() => Count = 0;
        public int? CurrentCudaDevice { get; set; } = 1;
        public bool SupportsPinning { get; set; } = true;
        public int Pins, Transfers, Recordings, Propagations;
        public TensorStorage Describe(int tensor) => tensor switch
        {
            1 => new(MemoryLocation.Cpu, -1, 16),
            2 or 5 => new(MemoryLocation.Cpu, -1, 16, true),
            3 => new(MemoryLocation.Cuda, 1, 16),
            4 => new(MemoryLocation.Xla, 0, 16),
            _ => throw new InvalidDataException()
        };
        public bool SameLayout(int first, int second) => Describe(first).Bytes == Describe(second).Bytes;
        public int ToCuda(int tensor, int device) { Transfers++; return 3; }
        public int Pin(int tensor, int? destination) { Pins++; return destination ?? (tensor == 2 ? 5 : 2); }
        public int StreamDevice(int stream) => stream == 10 ? 1 : 0;
        public void Record(int tensor, int stream) => Recordings++;
        public void PropagateXla(int input, int output) => Propagations++;
    }
}
