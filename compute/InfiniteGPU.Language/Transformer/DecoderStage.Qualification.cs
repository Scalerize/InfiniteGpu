using InfiniteGPU.Compute.Execution;
using TorchSharp;
using static TorchSharp.torch;

namespace InfiniteGPU.Language.Transformer;

public sealed partial class DecoderStage
{
    private static DecoderTrainingProfile QualifyTraining(StageDefinition definition, Device device, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        // Optional frozen projections do not own optimizer state. The adapter, its
        // gradients and checkpoints reside on the device selected for this stage.
        if (device.type == DeviceType.CPU) return DecoderTrainingProfile.Cpu(definition);
        if (device.type != DeviceType.CUDA || !cuda.is_available())
            throw new NotSupportedException("The selected device cannot train this adapter.");

        // Only the explicit local CUDA path reaches this check. Exercise the same
        // precision, backward, clipping norm and CPU export as the adapter before
        // reading a private base weight. No RNG state or calibration data is shared.
        using var scope = NewDisposeScope();
        using var recording = is_inference_mode_enabled() ? inference_mode(false) : null;
        using var gradients = enable_grad(true);
        Tensor Matrix(float value, bool trainable = true) =>
            tensor(new[] { value }, device: device).view(1, 1).requires_grad_(trainable);
        var x = Matrix(2);
        var weight = Matrix(3, false);
        var a = Matrix(1);
        var b = Matrix(2);
        var loss = (x.mm(weight) + x.mm(a).mm(b)).sum();
        loss.backward();
        using var disabled = no_grad();
        if (a.grad is not { } da || b.grad is not { } db || x.grad is not { } dx || weight.grad is not null ||
            loss.item<float>() != 10 || dx.item<float>() != 5 ||
            (da.to_type(ScalarType.Float64).pow_(2) + db.to_type(ScalarType.Float64).pow_(2)).sum().item<double>() != 20)
            throw new NotSupportedException("The CUDA adapter gradient check failed.");
        a.add_(da, -.125);
        b.add_(db, -.125);
        if (a.cpu().item<float>() != .5f || b.cpu().item<float>() != 1.75f || weight.item<float>() != 3)
            throw new NotSupportedException("The CUDA adapter update check failed.");
        ct.ThrowIfCancellationRequested();
        return DecoderTrainingProfile.QualifiedLocalCuda();
    }
}
