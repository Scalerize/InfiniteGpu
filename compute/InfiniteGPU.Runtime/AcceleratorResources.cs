namespace InfiniteGPU.Runtime;

/// <summary>Local device resources are not tensor graph values. No storage handle, stream,
/// allocator, or cache index is serialized in a program or shared with a peer.</summary>
public enum AcceleratorResource
{
    CudaTransfer, PinIfNeeded, PinCopy, PinInto, RecordStream, PropagateXla,
    ReadPlanCount, ReadPlanCapacity, ChangePlanCapacity, ClearPlans
}

public enum MemoryLocation { Cpu, Cuda, Xla, Other }

public readonly record struct TensorStorage(MemoryLocation Location, int Device, long Bytes, bool Pinned = false);

public interface IDeviceMemory<T> where T : struct
{
    TensorStorage Describe(T tensor);
    int? CurrentCudaDevice { get; }
    T ToCuda(T tensor, int device);
    bool SupportsPinning { get; }
    T Pin(T tensor, T? destination);
    bool SameLayout(T first, T second);
    int StreamDevice(T stream);
    void Record(T tensor, T stream);
    void PropagateXla(T input, T output);
}

public interface ICudaPlanCache
{
    int Device { get; }
    long Count { get; }
    long Capacity { get; set; }
    void Clear();
}

/// <summary>Provider-specific effects must run on the owner of the actual resources.
/// An unsupported device has no implicit conversion, inventory credit or CPU fallback.</summary>
public static class AcceleratorResources
{
    public static long? Plans(AcceleratorResource command, int device, ICudaPlanCache cache,
        long? capacity = null, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(cache);
        if (device < 0 || device != cache.Device ||
            (command == AcceleratorResource.ChangePlanCapacity) != capacity.HasValue ||
            capacity is < 0 or > int.MaxValue) throw Invalid();
        switch (command)
        {
            case AcceleratorResource.ReadPlanCount:
                return Checked(cache.Count);
            case AcceleratorResource.ReadPlanCapacity:
                return Checked(cache.Capacity);
            case AcceleratorResource.ChangePlanCapacity:
                cache.Capacity = capacity!.Value;
                return null;
            case AcceleratorResource.ClearPlans:
                cache.Clear();
                return null;
            default: throw Invalid();
        }

        static long Checked(long value) => value >= 0 ? value : throw Invalid();
    }

    public static T? Apply<T>(AcceleratorResource command, IDeviceMemory<T> owner, T input,
        T? auxiliary, long budget, CancellationToken token = default) where T : struct
    {
        token.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(owner);
        if (budget <= 0 || auxiliary.HasValue != (command is AcceleratorResource.PinInto or
            AcceleratorResource.RecordStream or AcceleratorResource.PropagateXla)) throw Invalid();
        var source = owner.Describe(input);
        if (source.Bytes <= 0 || source.Bytes > budget) throw Invalid();
        switch (command)
        {
            case AcceleratorResource.CudaTransfer:
                if (source.Location is not (MemoryLocation.Cpu or MemoryLocation.Cuda) ||
                    owner.CurrentCudaDevice is not int target || target < 0) throw Unavailable();
                if (source.Location == MemoryLocation.Cuda && source.Device == target) return input;
                var copy = owner.ToCuda(input, target);
                if (owner.Describe(copy) is not { Location: MemoryLocation.Cuda } cuda ||
                    cuda.Device != target || cuda.Bytes != source.Bytes || !owner.SameLayout(input, copy))
                    throw Invalid();
                return copy;
            case AcceleratorResource.PinIfNeeded:
            case AcceleratorResource.PinCopy:
            case AcceleratorResource.PinInto:
                if (source.Location != MemoryLocation.Cpu) throw Invalid();
                if (command == AcceleratorResource.PinIfNeeded && source.Pinned) return input;
                if (!owner.SupportsPinning) throw Unavailable();
                if (auxiliary is T destination && (!owner.SameLayout(input, destination) ||
                    owner.Describe(destination) is not { Location: MemoryLocation.Cpu, Pinned: true } output ||
                    output.Bytes != source.Bytes || EqualityComparer<T>.Default.Equals(input, destination)))
                    throw Invalid();
                var pinned = owner.Pin(input, auxiliary);
                if (owner.Describe(pinned) is not { Location: MemoryLocation.Cpu, Pinned: true } host ||
                    host.Bytes != source.Bytes || !owner.SameLayout(input, pinned) ||
                    EqualityComparer<T>.Default.Equals(input, pinned) ||
                    auxiliary.HasValue && !EqualityComparer<T>.Default.Equals(auxiliary.Value, pinned))
                    throw Invalid();
                return pinned;
            case AcceleratorResource.RecordStream:
                if (source.Location != MemoryLocation.Cuda || source.Device < 0 ||
                    owner.StreamDevice(auxiliary!.Value) != source.Device) throw Unavailable();
                owner.Record(input, auxiliary.Value);
                return null;
            case AcceleratorResource.PropagateXla:
                if (source.Location != MemoryLocation.Xla) throw Unavailable();
                var targetStorage = owner.Describe(auxiliary!.Value);
                if (targetStorage.Bytes <= 0 || targetStorage.Bytes > budget) throw Invalid();
                owner.PropagateXla(input, auxiliary.Value);
                return null;
            default: throw Invalid();
        }
    }

    private static NotSupportedException Unavailable() =>
        new("The owner does not expose the requested device resource.");
    private static InvalidDataException Invalid() =>
        new("Incompatible device, storage or resource command.");
}
