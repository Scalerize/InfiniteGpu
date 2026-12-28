using System.Globalization;

namespace InfiniteGPU.MobileProvider;

/// <summary>One non-exported Android 17 service binding. The OS supplies both caller IDs again on every call.</summary>
internal readonly record struct KernelBinding(int Uid, int Pid, Guid Nonce)
{
    internal const string Component = "com.scalerize.infinitegpu.IsolatedKernel";
    internal const int Execute = 1;
    internal const int Qualify = 2;
    internal const int MaxActionBytes = 112;
    internal const int MaxParcelBytes = 512;
    internal const int ReplyBytes = 24;
    internal static readonly TimeSpan CalibrationTimeout = TimeSpan.FromSeconds(12);
    // Android assigns 100,000 IDs per Android user. Reject system, SDK sandbox and cross-user identities.
    private const int UserRange = 100_000;

    internal string Action => FormattableString.Invariant($"{Component}/{Uid}/{Pid}/{Nonce:N}");

    internal static KernelBinding Parse(string action, int workerUid, int workerPid)
    {
        if (action.Length > MaxActionBytes || action.Split('/') is not [Component, var owner, var process, var key] ||
            !int.TryParse(owner, NumberStyles.None, CultureInfo.InvariantCulture, out int uid) ||
            !int.TryParse(process, NumberStyles.None, CultureInfo.InvariantCulture, out int pid) ||
            !Guid.TryParseExact(key, "N", out var nonce)) throw new InvalidDataException();
        var binding = new KernelBinding(uid, pid, nonce);
        binding.CheckWorker(workerUid, workerPid, nonce);
        if (action != binding.Action) throw new InvalidDataException();
        return binding;
    }

    internal void CheckWorker(int uid, int pid, Guid nonce)
    {
        if (Uid % UserRange is < 10_000 or >= 20_000 || Pid <= 0 || Nonce == Guid.Empty || nonce != Nonce ||
            uid / UserRange != Uid / UserRange || uid % UserRange < 90_000 || pid <= 0 || pid == Pid)
            throw new InvalidDataException("Invalid isolated worker identity.");
    }

    internal void CheckCaller(int uid, int pid, Guid nonce)
    {
        if (Nonce == Guid.Empty || uid != Uid || pid != Pid || nonce != Nonce)
            throw new InvalidDataException("Invalid kernel caller.");
    }
}
