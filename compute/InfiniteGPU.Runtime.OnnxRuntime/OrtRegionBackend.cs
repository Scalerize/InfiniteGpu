using System.Collections.Immutable;
using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.Runtime.OnnxRuntime;

/// <summary>One strict provider per session. A loaded driver alone is not proof of placement.</summary>
public sealed class OrtRegionBackend : IRegionBackend
{
    private readonly OrtEpDevice? _device;
    private readonly int _threads;
    public ExecutionTarget Target { get; }
    public bool SupportsVariableOutputs => true;
    public IRegionBackend Bind(Region region) =>
        ManagedCpu.Resolve(this, region, allowVectors: Target.Processor == Processor.Cpu && CpuVectorProgram.Prefer(region, _threads));
    public InfiniteGPU.Contracts.Models.TrainingRegionTimingsDto? TrainingTimings { get; private init; }
    public TrainingCapabilities Training => Target.Processor == Processor.Cpu
        ? TrainingCapabilities.Forward | TrainingCapabilities.Backward
        : (Measured(TrainingTimings?.Forward) ? TrainingCapabilities.Forward : TrainingCapabilities.None) |
          (Measured(TrainingTimings?.Backward) ? TrainingCapabilities.Backward : TrainingCapabilities.None);

    private bool Measured(InfiniteGPU.Contracts.Models.OnnxTimingsDto? phase) =>
        (Target.Processor == Processor.Gpu ? phase?.Gpu.Length : phase?.Npu.Length) > 0;

    public OrtRegionBackend WithTraining(TrainingMeasurements measurements) =>
        new(Target, _threads, _device) { TrainingTimings = measurements.For(this) };

    private OrtRegionBackend(ExecutionTarget target, int threads, OrtEpDevice? device = null)
    {
        if (threads < 1 || threads > Environment.ProcessorCount) throw new ArgumentOutOfRangeException(nameof(threads));
        Target = target;
        _threads = threads;
        _device = device;
    }

    public static OrtRegionBackend Cpu(int threads) => new(new(Processor.Cpu, "CPUExecutionProvider"), threads);

    /// <summary>Index must come from the host's verified DXGI adapter list.</summary>
    public static OrtRegionBackend DirectML(int adapter)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(adapter);
        return new(new(Processor.Gpu, "DmlExecutionProvider", adapter), 1);
    }

    public static OrtRegionBackend Npu(OrtEpDevice device)
    {
        if (device.HardwareDevice.Type != OrtHardwareDeviceType.NPU ||
            device.HardwareDevice.VendorId is 0 or 0x1414 ||
            device.EpName is not ("QNNExecutionProvider" or "OpenVINOExecutionProvider" or "VitisAIExecutionProvider"))
            throw new NotSupportedException("Unsupported NPU provider.");
        return new(new(Processor.Npu, device.EpName, unchecked((int)device.HardwareDevice.DeviceId)), 1, device);
    }

    public long RequiredBytes(Region region)
    {
        if (Target.Processor == Processor.Cpu) return region.TensorBytes;
        long bytes = region.TensorBytes;
        if (Target.Processor == Processor.Gpu) bytes = checked(bytes + region.IndexExpansionBytes);
        bool expanded = Target.Processor == Processor.Gpu
            ? RecurrentPlan.RequiresExpansion(region)
            : RecurrentPlan.CanExpand(region, directMl: false);
        return expanded ? checked(bytes + region.RecurrentScratch) : bytes;
    }

    internal bool Supports(Region region) =>
        !region.RequiresManaged && (Target.Processor != Processor.Gpu || RecurrentPlan.CanExpand(region, directMl: true));

    internal byte[] Model(Region region, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (!Supports(region)) throw new RegionUnavailableException(Target);
        return RegionModel.Compile(region, cancellation, directMl: Target.Processor == Processor.Gpu);
    }

    internal ImmutableArray<RegionPlanner.Slice> CpuSlices(Region region, CancellationToken ct)
    {
        if (Target.Processor != Processor.Cpu || region.RequiresManaged || !RegionModel.RequiresCpuSplit(region, ct))
            return [];
        return RegionPlanner.SplitForPorts(region, Region.MaximumOutputs, ct, RegionModel.CpuImportGroup,
            inputPorts: Region.MaximumInputs).Parts;
    }

    public ICompiledRegion Compile(Region region, CancellationToken cancellation)
    {
        var slices = CpuSlices(region, cancellation);
        return slices.IsEmpty ? CompileModel(Model(region, cancellation), region, cancellation, out _) :
            ManagedCpu.CompileNative(this, region, slices, cancellation);
    }

    internal ICompiledRegion CompileModel(byte[] model, Region region, CancellationToken cancellation,
        out long modelBytes)
    {
        modelBytes = model.LongLength;
        try { return Open(model, region, cancellation); }
        catch (RegionUnavailableException error) when (Target.Processor == Processor.Npu &&
            error.Reason is RegionOutcome.CompilationUnavailable or RegionOutcome.PlacementNotVerified &&
            region.RecurrentScratch != 0 && RecurrentPlan.CanExpand(region, directMl: false))
        {
            // Different NPU compilers support different fused kernels. Retry only construction,
            // with the same strict provider and a bounded graph of ordinary tensor operations.
            cancellation.ThrowIfCancellationRequested();
            var expanded = RegionModel.Compile(region, cancellation, directMl: false, expandRecurrent: true);
            modelBytes = expanded.LongLength;
            return Open(expanded, region, cancellation);
        }
    }

    private ICompiledRegion Open(byte[] model, Region region, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (!TrainingPhasePolicy.AllowsRegion(this, region))
            throw new RegionUnavailableException(Target, reason: RegionOutcome.UnsupportedPhase);
        try
        {
            using var options = new SessionOptions
            {
                IntraOpNumThreads = _threads, InterOpNumThreads = 1,
                ExecutionMode = ExecutionMode.ORT_SEQUENTIAL, EnableMemoryPattern = false,
                LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR
            };
            if (Target.Processor != Processor.Cpu)
            {
                options.AddSessionConfigEntry("session.disable_cpu_ep_fallback", "1");
                // At a cut, an intermediate and its consumer can both be outputs.
                // Keep both materialized when DirectML would otherwise fuse the pair.
                if (_device == null && region.Outputs.Length > 1)
                    options.GraphOptimizationLevel = GraphOptimizationLevel.ORT_DISABLE_ALL;
                if (_device != null)
                    options.AppendExecutionProvider(OrtEnv.Instance(), [_device], new Dictionary<string, string>());
                else if (OperatingSystem.IsWindows()) options.AppendExecutionProvider_DML(Target.Index);
                else throw new RegionUnavailableException(Target, reason: RegionOutcome.MissingProvider);
            }
            InferenceSession session;
            try { session = new InferenceSession(model, options); }
            catch (OnnxRuntimeException error)
            {
                // A portable model can require a kernel missing even on CPU (e.g. Where on Bool).
                // Only construction can reject the region here. A fault during Run must never retry it.
                cancellation.ThrowIfCancellationRequested();
                throw new RegionUnavailableException(Target, error);
            }
            try
            {
                cancellation.ThrowIfCancellationRequested();
                if (Target.Processor != Processor.Cpu && !HasPlacement(session))
                    throw new RegionUnavailableException(Target, reason: RegionOutcome.PlacementNotVerified);
                return new Compiled(session, region, Target);
            }
            catch
            {
                session.Dispose();
                throw;
            }
        }
        catch (Exception error) when (Target.Processor != Processor.Cpu &&
            error is OnnxRuntimeException or DllNotFoundException or EntryPointNotFoundException or NotSupportedException)
        {
            throw new RegionUnavailableException(Target, error, error is DllNotFoundException or EntryPointNotFoundException
                ? RegionOutcome.MissingProvider : RegionOutcome.CompilationUnavailable);
        }
    }

    private bool HasPlacement(InferenceSession session)
    {
        var type = Target.Processor == Processor.Gpu ? OrtHardwareDeviceType.GPU : OrtHardwareDeviceType.NPU;
        if (!session.GetEpDeviceForInputs().Any(device => device != null &&
            device.EpName.Equals(Target.Provider, StringComparison.OrdinalIgnoreCase) &&
            device.HardwareDevice is { VendorId: not (0 or 0x1414) } hardware && hardware.Type == type &&
            (_device == null || hardware.VendorId == _device.HardwareDevice.VendorId &&
                hardware.DeviceId == _device.HardwareDevice.DeviceId))) return false;
        if (type == OrtHardwareDeviceType.NPU) return true;
        using var outputs = session.GetMemoryInfosForOutputs();
        return outputs.Any(output => output.Name.Equals("DML", StringComparison.OrdinalIgnoreCase));
    }

    private sealed class Compiled(InferenceSession session, Region region, ExecutionTarget target) : ICompiledRegion
    {
        public ExecutionTarget? ObservedTarget => target;
        private readonly string[] _inputNames = Enumerable.Range(0, region.InputCount).Select(RegionModel.Name).ToArray();
        private readonly string[] _outputNames = region.Outputs.Select(RegionModel.Name).ToArray();

        public ImmutableArray<byte[]> Run(IReadOnlyList<byte[]> inputs, CancellationToken cancellation) =>
            RunWithDimensions(inputs, cancellation, out _);

        public ImmutableArray<byte[]> RunWithDimensions(IReadOnlyList<byte[]> inputs, CancellationToken cancellation,
            out ImmutableArray<ImmutableArray<long>> dimensions)
        {
            dimensions = [];
            cancellation.ThrowIfCancellationRequested();
            if (inputs.Count != region.InputCount) throw new InvalidDataException("Incorrect input count.");
            region.ValidateIndexedInputs(inputs, cancellation);
            var values = new OrtValue[inputs.Count];
            try
            {
                for (int i = 0; i < inputs.Count; i++)
                {
                    var spec = region.Values[i];
                    if (inputs[i].Length != spec.Bytes) throw new InvalidDataException("Incorrect tensor size.");
                    if (spec.Type == ScalarType.Bool && inputs[i].AsSpan().ContainsAnyExcept((byte)0, (byte)1))
                        throw new InvalidDataException("Invalid boolean tensor.");
                    var type = spec.Type switch
                    {
                        ScalarType.Float32 => TensorElementType.Float, ScalarType.Bool => TensorElementType.Bool,
                        ScalarType.UInt8 => TensorElementType.UInt8, ScalarType.Int8 => TensorElementType.Int8,
                        ScalarType.Int32 => TensorElementType.Int32,
                        ScalarType.UInt64 => TensorElementType.UInt64,
                        ScalarType.Int64 => TensorElementType.Int64, _ => throw new InvalidDataException("Unknown tensor type.")
                    };
                    var value = OrtValue.CreateAllocatedTensorValue(OrtAllocator.DefaultInstance, type, spec.Dimensions.ToArray());
                    values[i] = value;
                    if (spec.Type == ScalarType.Float32)
                        inputs[i].CopyTo(MemoryMarshal.AsBytes(value.GetTensorMutableDataAsSpan<float>()));
                    else if (spec.Type == ScalarType.Int32)
                        inputs[i].CopyTo(MemoryMarshal.AsBytes(value.GetTensorMutableDataAsSpan<int>()));
                    else if (spec.Type == ScalarType.Int64)
                        inputs[i].CopyTo(MemoryMarshal.AsBytes(value.GetTensorMutableDataAsSpan<long>()));
                    else if (spec.Type == ScalarType.UInt64)
                        inputs[i].CopyTo(MemoryMarshal.AsBytes(value.GetTensorMutableDataAsSpan<ulong>()));
                    else if (spec.Type == ScalarType.UInt8)
                        inputs[i].CopyTo(value.GetTensorMutableDataAsSpan<byte>());
                    else if (spec.Type == ScalarType.Int8)
                        inputs[i].CopyTo(MemoryMarshal.AsBytes(value.GetTensorMutableDataAsSpan<sbyte>()));
                    else inputs[i].CopyTo(MemoryMarshal.AsBytes(value.GetTensorMutableDataAsSpan<bool>()));
                }
                using var options = new RunOptions();
                using var registration = cancellation.Register(static s => ((RunOptions)s!).Terminate = true, options);
                using var outputs = session.Run(options, _inputNames, values, _outputNames);
                var result = ImmutableArray.CreateBuilder<byte[]>(region.Outputs.Length);
                var shapes = region.HasVariableOutputs
                    ? ImmutableArray.CreateBuilder<ImmutableArray<long>>(region.Outputs.Length) : null;
                foreach (var output in outputs)
                {
                    cancellation.ThrowIfCancellationRequested();
                    var spec = region.Values[region.Outputs[result.Count]];
                    var info = output.GetTensorTypeAndShape();
                    int bytes = spec.CheckedBytes((ScalarType)info.ElementDataType, info.Shape);
                    shapes?.Add([.. info.Shape]);
                    result.Add(bytes == 0 ? [] : spec.Type switch
                    {
                        ScalarType.Float32 => MemoryMarshal.AsBytes(output.GetTensorDataAsSpan<float>()).ToArray(),
                        ScalarType.Int32 => MemoryMarshal.AsBytes(output.GetTensorDataAsSpan<int>()).ToArray(),
                        ScalarType.Int64 => MemoryMarshal.AsBytes(output.GetTensorDataAsSpan<long>()).ToArray(),
                        ScalarType.UInt64 => MemoryMarshal.AsBytes(output.GetTensorDataAsSpan<ulong>()).ToArray(),
                        ScalarType.Bool => MemoryMarshal.AsBytes(output.GetTensorDataAsSpan<bool>()).ToArray(),
                        ScalarType.UInt8 => output.GetTensorDataAsSpan<byte>().ToArray(),
                        ScalarType.Int8 => MemoryMarshal.AsBytes(output.GetTensorDataAsSpan<sbyte>()).ToArray(),
                        _ => throw new InvalidDataException("Unknown tensor type.")
                    });
                }
                if (shapes != null) dimensions = shapes.MoveToImmutable();
                return result.MoveToImmutable();
            }
            catch (OnnxRuntimeException) when (cancellation.IsCancellationRequested)
            {
                throw new OperationCanceledException(cancellation);
            }
            finally
            {
                foreach (var value in values) value?.Dispose();
            }
        }

        public void Dispose() => session.Dispose();
    }
}
