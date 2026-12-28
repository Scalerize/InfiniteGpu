using InfiniteGPU.Runtime;
using static InfiniteGPU.Desktop.Services.Isolation.InferenceProtocol;

namespace InfiniteGPU.Desktop.Services.Isolation;

/// <summary>Fixed-size evidence from the sandbox. Adapter identities and tensor sizes stay host-owned.</summary>
internal static class InferenceReceipt
{
    internal static void Write(BinaryWriter writer, IReadOnlyList<RegionAttempt> attempts)
    {
        if (attempts.Count is < 1 or > 3) throw Invalid();
        var last = attempts[^1];
        bool managed = last.Planned.Provider == "ManagedCpu";
        for (int i = 0; i < attempts.Count - 1; ++i)
            if (attempts[i].Planned.Provider == "ManagedCpu" || attempts[i].Observed.Provider == "ManagedCpu")
                throw Invalid();
        if (managed != (last.Observed.Provider == "ManagedCpu")) throw Invalid();
        if (managed && (last.Planned != last.Observed || last.Planned.Processor != Processor.Cpu ||
            last.Outcome != RegionOutcome.Executed || last.StepCount < 1)) throw Invalid();
        writer.Write((byte)(attempts.Count | (managed ? 0x80 : 0)));
        writer.Write(attempts[0].StepCount);
        foreach (var attempt in attempts)
        {
            writer.Write((byte)attempt.Planned.Processor);
            writer.Write((byte)attempt.Observed.Processor);
            writer.Write((byte)attempt.Outcome);
            writer.Write(attempt.Compilation.Ticks);
            writer.Write(attempt.Execution.Ticks);
        }
    }

    internal static RegionAttempt[] Read(BinaryReader reader, WorkerDevice request, DeviceKind usage)
    {
        int header = reader.ReadByte();
        bool managed = (header & 0x80) != 0;
        int count = header & 0x7f;
        int steps = reader.ReadInt32();
        if (count is < 1 or > 3 || steps is < 0 or > OnnxEnvelope.MaxNodes ||
            request.Required && count != 1) throw Invalid();
        var attempts = new RegionAttempt[count];
        int used = 0;
        for (int i = 0; i < count; ++i)
        {
            var planned = (Processor)reader.ReadByte();
            var observed = (Processor)reader.ReadByte();
            var outcome = (RegionOutcome)reader.ReadByte();
            var compilation = TimeSpan.FromTicks(reader.ReadInt64());
            var execution = TimeSpan.FromTicks(reader.ReadInt64());
            var kind = planned switch
            {
                Processor.Cpu => DeviceKind.Cpu,
                Processor.Gpu => DeviceKind.Gpu,
                Processor.Npu => DeviceKind.Npu,
                _ => throw Invalid()
            };
            // Only the final attempt may use the CPU or deliver outputs. A failed
            // accelerator may not be retried under another adapter identifier.
            int mask = 1 << (int)kind;
            if ((used & mask) != 0 || !request.Accepts(kind) ||
                compilation < TimeSpan.Zero || compilation > TimeSpan.FromDays(1) ||
                execution < TimeSpan.Zero || execution > TimeSpan.FromDays(1)) throw Invalid();
            used |= mask;
            if (i == count - 1)
            {
                bool optional = !request.Required && request.Kind is DeviceKind.Gpu or DeviceKind.Npu;
                if (outcome != RegionOutcome.Executed ||
                    !(observed == planned && usage == kind && (!optional || kind == DeviceKind.Cpu) ||
                        optional && kind != DeviceKind.Cpu && observed == Processor.Unverified && usage == DeviceKind.Cpu))
                    throw Invalid();
            }
            else if (kind == DeviceKind.Cpu || observed != Processor.Unverified ||
                outcome is not (RegionOutcome.CompilationUnavailable or RegionOutcome.MissingProvider or
                    RegionOutcome.PlacementNotVerified or RegionOutcome.CapacityExceeded or RegionOutcome.ExecutionUnavailable))
                throw Invalid();
            bool managedResult = managed && i == count - 1;
            if (managedResult && (planned != Processor.Cpu || observed != Processor.Cpu ||
                outcome != RegionOutcome.Executed || steps < 1)) throw Invalid();
            var cpu = new ExecutionTarget(Processor.Cpu, "ManagedCpu");
            attempts[i] = new(0, steps, request.Phase, managedResult ? cpu : request.Target(planned),
                managedResult ? cpu : request.Target(observed),
                outcome, 0, 0, compilation, execution);
        }
        return attempts;
    }
}
