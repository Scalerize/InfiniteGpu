using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Backend.Features.Language.Domain;

/// <summary>Cold downloads run concurrently at startup. A forward pass may subsequently
/// wait for each provider in turn. All participants need the same two deadlines.</summary>
internal sealed class DecoderDeadlines(LanguageOptions policy)
{
    private double _preparation;
    private double _pass;

    internal void Include(WeightReads reads, double? measuredMbps, int passes = 1)
    {
        double rate = measuredMbps is > 0 ? Math.Min(measuredMbps.Value, policy.WeightTransferMbps) : policy.WeightTransferMbps;
        double secondsPerByte = policy.BandwidthWeight / (Math.Max(.01, rate) * 125000);
        _preparation = Math.Max(_preparation, reads.PreparationBytes * secondsPerByte);
        _pass += reads.PassBytes * secondsPerByte * passes;
    }

    internal WorkerAssignment Apply(WorkerAssignment assignment, long calls)
    {
        int added = policy.AdditionalTransferSeconds;
        if (added <= 0 || assignment.Job.Epochs > 0) return assignment;

        // The observed link can include a slower upload rate. When even one pass
        // saturates the allowance, do not spend it all on the initial download.
        // Leave each part a share proportional to its cold transfer time.
        int total = policy.StartupSeconds + policy.WorkSeconds + added;
        double first = _preparation + _pass;
        double preparation = first > total ? _preparation / first * total : _preparation;
        int startupExtra = Extra(preparation, policy.StartupSeconds,
            Math.Max(0, Math.Min(added, 86400 - policy.ConnectSeconds - policy.StartupSeconds)));
        int workExtra = Extra(_pass * calls, policy.WorkSeconds,
            Math.Min(added - startupExtra, 604800 - policy.WorkSeconds));
        int work = policy.WorkSeconds + workExtra;
        // A connected peer can be silent while another reads its assigned matrices.
        // Keep the normal heartbeat, lease expiry and control channel limits in force.
        int wait = assignment.Job.Layers.Length > 1 && _pass > policy.IdleSeconds
            ? (int)Math.Min(Math.Ceiling(_pass), work) : 0;
        return assignment with
        {
            StartupSeconds = policy.StartupSeconds + startupExtra, WorkSeconds = work,
            WeightReadSeconds = wait
        };
    }

    private static int Extra(double estimate, int current, int limit) =>
        (int)Math.Clamp(Math.Ceiling(estimate) - current, 0, limit);
}
