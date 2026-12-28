using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;

namespace InfiniteGPU.MobileProvider;

/// <summary>Only the canonical portable model, typed tensor bytes and scalar limits cross into the engine.</summary>
internal sealed record KernelCall(byte[] Model, TensorRegion Region, byte[][] Inputs, KernelLimits Limits,
    long RamBytes, long TransferBytes, long TensorBytes)
{
    internal ExecutionTarget CpuTarget => OrtRegionBackend.Cpu(Limits.Threads).Bind(Region).Target;

    internal void Validate(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (Limits.Threads is < 1 or > 4 || Limits.Threads > Environment.ProcessorCount ||
            RamBytes is <= 0 or > (8L << 30) || TransferBytes is <= 0 or > (32L << 30) || TensorBytes <= 0)
            throw new InvalidDataException();
        PhoneKernel.RequireBudget(Region, RamBytes, TransferBytes, TensorBytes, Model.Length);
        PhoneKernel.ValidateInputs(Region, Inputs, ct);
    }

    internal void ValidateResult(RegionResult result, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (result.Attempts.IsDefault ||
            result.Attempts is not [{ FirstStep: 0, Outcome: RegionOutcome.Executed } attempt] ||
            attempt.StepCount != Region.Steps.Length || attempt.Phase != Region.Phase ||
            attempt.Planned != result.Target || attempt.Observed != result.Target ||
            !Limits.Permits(result.Target.Processor) ||
            result.Target.Processor == Processor.Cpu && result.Target != CpuTarget ||
            result.Target.Processor != Processor.Cpu && !PhoneAcceleration.CanAccelerate(Region) ||
            result.Elapsed < TimeSpan.Zero || result.Elapsed > PhoneKernel.Deadline ||
            attempt.Compilation < TimeSpan.Zero || attempt.Compilation > PhoneKernel.Deadline ||
            attempt.Execution < TimeSpan.Zero || attempt.Execution > result.Elapsed ||
            result.Tensors.IsDefault || result.Tensors.Length != Region.Outputs.Length)
            throw new InvalidDataException();
        PhoneKernel.ValidateOutputs(Region, Inputs, result, ct);
        if (attempt.InputBytes != Inputs.Sum(x => x.LongLength) ||
            attempt.OutputBytes != result.Tensors.Sum(x => x.LongLength))
            throw new InvalidDataException("Incorrect tensor byte counts.");
    }
}
