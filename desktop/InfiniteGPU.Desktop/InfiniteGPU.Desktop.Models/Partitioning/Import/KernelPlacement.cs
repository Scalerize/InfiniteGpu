using InfiniteGPU.Contracts.Models;
using System;
using System.IO;
using System.Threading;

namespace InfiniteGPU.Desktop.Services.Partitioning;

/// <summary>Verify the granted device against the source before reading feeds or uploading any stages.</summary>
internal static class KernelPlacement
{
    internal static void VerifyGrant(SubtaskDto subtask)
    {
        if (subtask.ExecutionSpec?.KernelProfile is not { } profile) return;
        if (!KernelRuntimeDto.Current.Supports(profile))
            throw new NotSupportedException("The graph requires a newer desktop runtime.");
        if (subtask.ResourceRequirements?.CanPlaceInference(profile) == false ||
            subtask.ExecutionSpec.CompilerRequiresAccelerator && profile.CpuOnly)
            throw new NotSupportedException("The graph cannot run on the reserved device.");
    }

    // Seek over tensor payloads. Captured metadata can contain external weight
    // references, so the guard must also run before expanding a pinned stage.
    internal static KernelProfileDto? Inspect(byte[] model, bool accelerator, CancellationToken token)
    {
        using var stream = new MemoryStream(model, writable: false);
        var reader = new OnnxSignatureReader(stream, token);
        var signature = reader.Read();
        var observed = signature.KernelProfile;
        if (observed?.CpuOnly == true && reader.HasArithmetic)
            observed = GraphArithmetic.Inspect(stream, signature, token).KernelProfile;
        if (observed != null && !KernelRuntimeDto.Current.Supports(observed))
            throw new NotSupportedException("The graph requires a newer desktop runtime.");
        if (accelerator && observed?.CpuOnly == true)
            throw new NotSupportedException("The ONNX graph requires CPU execution without an accelerator reservation.");
        // A null response is valid for an ordinary CPU graph. Accelerator plans
        // need a positive, V5-compatible acknowledgement even for an Identity.
        return observed ?? (accelerator ? KernelRuntimeDto.Current.Profile : null);
    }
}
