using System.Security.Cryptography;
using System.Text.Json;
using InfiniteGPU.Compute.Operators;
using TensorRegion = InfiniteGPU.Runtime.TensorRegion;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.Delegation;

namespace InfiniteGPU.MobileProvider;

/// <summary>One granted in-memory region. Downloaded graphs are never given directly to a native parser.</summary>
internal sealed class PortableExecution(MobileArtifacts files, IKernelChannel kernel, PhoneAcceleration? acceleration = null)
{
    // Verify the exact managed exporter, parser and native CPU runtime loaded by this process.
    // An architecture or installed package name cannot establish execution capability.
    internal static readonly Lazy<Task<bool>> Available = new(() => Task.Run(async () =>
    {
        try { return await ProbeAsync(new LocalKernel(), default).ConfigureAwait(false); }
        catch (Exception) { return false; }
    }));

    internal static async Task<bool> ProbeAsync(IKernelChannel kernel, CancellationToken ct)
    {
        // Verify both engines on the same live channel. Ordinary and managed segments are
        // separate calls on the wire, as they are for a real region split by the planner.
        var native = new TensorRegion([new(ScalarType.Float32, [1])],
        [
            new(new TensorOperation(OperationKind.Add), [0, 0]),
            new(new TensorOperation(OperationKind.Sin), [0]),
            new(new TensorOperation(OperationKind.Greater), [1, 0])
        ], [1, 2, 3], 16);
        var output = await Probe(native, [BitConverter.GetBytes(2.5f)], kernel, ct).ConfigureAwait(false);
        if (output is not { Tensors: [{ Length: 4 }, { Length: 4 }, [1]] } ||
            BitConverter.ToSingle(output.Tensors[0]) != 5f ||
            !(MathF.Abs(BitConverter.ToSingle(output.Tensors[1]) - MathF.Sin(2.5f)) <= 1e-6f))
            return false;

        var managed = new TensorRegion([new(ScalarType.UInt8, [1], affineQuantized: true)],
        [
            new(new QuantizedTensorOperation(AffineFunction.Dequantize, false), [0]),
            new(new TensorBitCast(ScalarType.Int32), [1])
        ], [2], 64);
        byte[] quantized = new byte[managed.Values[0].Bytes];
        new AffineParameters(0.25, 128, false).Write(quantized);
        quantized[^1] = 132;
        var bits = await Probe(managed, [quantized], kernel, ct).ConfigureAwait(false);
        return bits is { Tensors: [{ Length: 4 }] } &&
            BitConverter.ToInt32(bits.Tensors[0]) == BitConverter.SingleToInt32Bits(1f);
    }

    // Permissions granted for a phase never outlive this channel. Failure to qualify
    // either phase preserves ordinary inference on an otherwise healthy connection.
    internal static async Task<bool> ProbePhasesAsync(IKernelChannel kernel, CancellationToken ct)
    {
        try
        {
            var vector = new TensorSpec(ScalarType.Float32, [2]);
            var forward = new TensorRegion([vector, vector],
                [new(new TensorOperation(OperationKind.Mul), [0, 1]),
                 new(new TensorOperation(OperationKind.Relu), [2])], [2, 3], 128)
                 { Phase = RegionPhase.Forward };
            var backward = new TensorRegion([vector, vector, vector],
                [new(new ActivationGradient(OperationKind.ThresholdGradient), [0, 1]),
                 new(new TensorOperation(OperationKind.Mul), [3, 2])], [4], 128)
                 { Phase = RegionPhase.Backward };

            byte[] weight = Values(2, 3);
            var state = await Probe(forward, [Values(-2, 4), weight], kernel, ct).ConfigureAwait(false);
            if (state is not { Tensors: [var saved, var activation] } ||
                !Matches(saved, -4, 12) || !Matches(activation, 0, 12)) return false;
            var gradient = await Probe(backward, [Values(5, -6), saved, weight], kernel, ct).ConfigureAwait(false);
            return gradient is { Tensors: [var dx] } && Matches(dx, 0, -18);
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or AccessViolationException))
        {
            ct.ThrowIfCancellationRequested();
            return false;
        }

        static byte[] Values(float first, float second) =>
            [.. BitConverter.GetBytes(first), .. BitConverter.GetBytes(second)];
        static bool Matches(byte[] tensor, float first, float second) =>
            tensor.Length == 8 && BitConverter.ToSingle(tensor, 0) == first && BitConverter.ToSingle(tensor, 4) == second;
    }

    private static async Task<RegionResult?> Probe(TensorRegion sample, byte[][] inputs, IKernelChannel kernel,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var bytes = PortableRegionGraph.Compile(sample, ct);
        var region = PortableRegionGraph.Read(bytes, ct);
        if (sample.Phase != region.Phase) return null;
        var request = new KernelCall(bytes, region, inputs, new(1, false, false),
            128L << 20, 1 << 20, sample.TensorBytes);
        request.Validate(ct);
        var result = await kernel.ExecuteAsync(request, null, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (result.ObservedTarget != result.Target || result.Target != request.CpuTarget) return null;
        request.ValidateResult(result, ct);
        return result;
    }

    private static RegionPhase AuthorizedPhase(string? phase, HardwareCapabilitiesDto offer) => phase switch
    {
        null => RegionPhase.Inference,
        "forward" when offer.LogicalRegionPhases => RegionPhase.Forward,
        "backward" when offer.LogicalRegionPhases => RegionPhase.Backward,
        _ => throw Invalid()
    };

    internal static RegionReuseDto Authorize(RegionLease lease, string account, HardwareCapabilitiesDto offer)
    {
        if (PhoneKernel.Draining || lease.LeaseId == Guid.Empty || string.IsNullOrWhiteSpace(account) ||
            lease.ProviderUserId != account || offer.PersonalOnly ||
            offer.Engines is not { Version: WorkerEngineProfileDto.Revision, PortableRegions: true,
                OnnxTraining: false, LoraTraining: false } ||
            offer.CpuCoreCount is < 1 or > 4 || lease.GraphBytes is <= 0 ||
            lease.Subtask is not { TaskType: TaskType.Inference, ParametersJson.Length: > 0 and <= 131072 } task ||
            System.Text.Encoding.UTF8.GetByteCount(task.ParametersJson) > 131072 ||
            task.Id == Guid.Empty || task.TaskId == Guid.Empty ||
            task.AssignedProviderId != account ||
            task.ExecutionSpec is not
            {
                RunMode: "inference", PortableProfile: WorkerEngineProfileDto.PortableRegionProfile,
                KernelProfile: null, CapturedSgd: null, SgdBatch: null,
                TrainingRound: null, Compilation: null, TrainConfig: null, Language: null,
                SliceInputs: false, CompilerRequiresAccelerator: false, RegionReuse: { } source
            } grant ||
            task.ResourceRequirements is not
            {
                RequiresGpu: false, RequiresNpu: false, VideoMemoryBytes: 0, RamBytes: > 0, DiskBytes: > 0
            } resources || resources.RamBytes > offer.AvailableRamBytes || resources.DiskBytes > offer.AvailableDiskBytes ||
            grant.ExpectedModelSha256 is { } digest && (digest.Length != 64 || !digest.All(char.IsAsciiHexDigit)) ||
            !source.ValidFor(task.TaskId, PortableRegionGraph.MaximumGraphBytes, resources.DiskBytes) ||
            !ArtifactReference.IsFor(grant.OnnxModelUrl, task.TaskId, source.SourceSubtaskId,
                TaskUploadFileType.Model, "model", "onnx"))
            throw Invalid();
        _ = AuthorizedPhase(grant.RegionPhase, offer);
        return source;
    }

    internal async Task<SubmitResultDto> ExecuteAsync(RegionLease lease, string account, HardwareCapabilitiesDto offer,
        CancellationToken ct)
    {
        var source = Authorize(lease, account, offer);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lifetime.CancelAfter(source.Remaining(DateTimeOffset.UtcNow));
        ct = lifetime.Token;
        ct.ThrowIfCancellationRequested();
        var task = lease.Subtask;
        var settings = JsonSerializer.Deserialize(task.ParametersJson, ProviderJson.Default.RegionSettings);
        if (settings?.Inference is not
            { Bindings.Length: > 0 and <= PortableRegionGraph.MaximumPorts, Outputs.Length: > 0 and <= PortableRegionGraph.MaximumPorts } ports ||
            ports.Bindings.Length != source.Sources.Inputs.Length)
            throw Invalid();

        // Reassignment changes only the output destination. Reauthorize every logical source
        // against the server manifest on every attempt. No files are retained across grants.
        var addresses = new ArtifactAddress[ports.Bindings.Length];
        for (int i = 0; i < addresses.Length; i++)
        {
            string name = RegionModel.Name(i);
            if (ports.Bindings[i] is not { PayloadType: "Binary", FileFormat: null or "npy", Payload: null } input || input.TensorName != name ||
                !ArtifactReference.IsFor(input.FileUrl, task.TaskId, source.SourceSubtaskId, TaskUploadFileType.Input, name, "npy"))
                throw Invalid();
            addresses[i] = new(task.TaskId, source.SourceSubtaskId, TaskUploadFileType.Input, name, "npy");
        }
        var model = await files.DownloadAsync(new(task.TaskId, source.SourceSubtaskId, TaskUploadFileType.Model, "model", "onnx"),
            checked((int)source.GraphBytes), ct).ConfigureAwait(false);
        var hash = SHA256.HashData(model);
        if (model.Length != source.GraphBytes ||
            !RegionSourceDigests.FromSha256(source.Scope, hash).Equals(source.Sources.Graph, StringComparison.OrdinalIgnoreCase) ||
            task.ExecutionSpec.ExpectedModelSha256 is { } digest && !Convert.ToHexString(hash).Equals(digest, StringComparison.OrdinalIgnoreCase))
            throw Invalid();
        var region = PortableRegionGraph.Read(model, ct);
        if (region.Phase != AuthorizedPhase(task.ExecutionSpec.RegionPhase, offer) ||
            region.InputCount != ports.Bindings.Length || region.Outputs.Length != ports.Outputs.Length) throw Invalid();
        PhoneKernel.RequireBudget(region, task.ResourceRequirements.RamBytes, task.ResourceRequirements.DiskBytes,
            lease.GraphBytes, model.Length);
        for (int i = 0; i < ports.Outputs.Length; i++)
        {
            if (ports.Outputs[i] is not { PayloadType: "Binary", FileFormat: "npy", Payload: null, FileUrl: null } output ||
                output.TensorName != RegionModel.Name(region.Outputs[i])) throw Invalid();
        }

        var headers = new byte[region.InputCount][];
        long total = 0;
        for (int i = 0; i < headers.Length; ++i)
        {
            headers[i] = PortableRegionGraph.Header(region.Values[i]);
            total = checked(total + headers[i].Length + region.Values[i].Bytes);
        }
        if (total != source.InputBytes) throw Invalid();
        var inputs = new byte[region.InputCount][];
        for (int i = 0; i < inputs.Length; i++)
        {
            var spec = region.Values[i];
            var header = headers[i];
            int length = checked(header.Length + spec.Bytes);
            var file = await files.DownloadAsync(addresses[i], length, ct).ConfigureAwait(false);
            if (file.Length != length || !file.AsSpan().StartsWith(header) ||
                !RegionSourceDigests.Compute(source.Scope, file).Equals(source.Sources.Inputs[i], StringComparison.OrdinalIgnoreCase))
                throw Invalid();
            inputs[i] = file[header.Length..];
        }

        ct.ThrowIfCancellationRequested();
        var grant = task.ExecutionState?.AutomaticOnnx;
        var request = new KernelCall(model, region, inputs, KernelLimits.For(offer, grant),
            task.ResourceRequirements.RamBytes, task.ResourceRequirements.DiskBytes, lease.GraphBytes ?? region.TensorBytes);
        request.Validate(ct);
        var result = await kernel.ExecuteAsync(request, acceleration, ct).ConfigureAwait(false);
        request.ValidateResult(result, ct);
        bool accelerated = result.Target.Processor != Processor.Cpu;
        var outputs = new OutputReceipt[region.Outputs.Length];
        for (int i = 0; i < outputs.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            int slot = region.Outputs[i];
            var spec = region.Values[slot];
            byte[] header = region.HasVariableOutputs
                ? PortableRegionGraph.Header(spec, result.OutputDimensions[i].AsSpan())
                : PortableRegionGraph.Header(spec);
            byte[] data = [.. header, .. result.Tensors[i]];
            outputs[i] = await files.UploadAsync(lease, RegionModel.Name(slot), data, ct).ConfigureAwait(false);
        }
        return new SubmitResultDto
        {
            LeaseId = lease.LeaseId, SubtaskId = task.Id, CompletedAtUtc = DateTimeOffset.UtcNow, Outputs = outputs,
            Metrics = new ExecutionMetricsDto
            {
                RegionPhase = task.ExecutionSpec.RegionPhase,
                Device = result.Target.Processor.ToString().ToLowerInvariant(),
                SharedMemory = accelerated, AcceleratorBytes = accelerated ? region.TensorBytes : 0,
                ComputeSeconds = result.Elapsed.TotalSeconds, DurationSeconds = result.Elapsed.TotalSeconds,
                WorkingBytes = region.TensorBytes, MemoryGBytes = (double)region.TensorBytes / PhoneResources.GiB
            }
        };
    }

    private static InvalidDataException Invalid() => new("Unsupported phone assignment.");
}
