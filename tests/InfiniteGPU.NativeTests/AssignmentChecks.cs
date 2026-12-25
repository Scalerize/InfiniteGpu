using InfiniteGPU.Compute.Hub;

internal static class AssignmentChecks
{
    internal static void Verify(PipelineBundle original, string task, PipelineBundle current)
    {
        int now = current.Network!.Blocks, before = original.Network!.Blocks;
        if (original.ForAssignment(task, 1, null).Network != current.Network ||
            original.ForAssignment(task, 1, now).Network != current.Network ||
            original.ForAssignment(task, 1, before).Network != (before == now ? current.Network : original.Network))
            throw new InvalidDataException("A pinned feature plan selected the wrong weights.");
        Reject(now - 1);
        Reject(before + 1);
        for (int end = now + 1; end < before; ++end) Reject(end);

        void Reject(int end)
        {
            try { original.ForAssignment(task, 1, end); }
            catch (InvalidDataException) { return; }
            throw new InvalidDataException($"Accepted {end} blocks for {task}.");
        }
    }
}
