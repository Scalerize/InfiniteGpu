using InfiniteGPU.PythonBridge;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using InfiniteGPU.Runtime.PyTorch;
using InfiniteGPU.TestHost;

namespace InfiniteGPU.PythonBridgeTests;

internal static class DesktopChecks
{
    internal static async Task Run(string archive, byte[] model, string digest, bool gradients,
        string? installation = null)
    {
        var executor = new ObservedExecutor(new FxRegionExecutor(
            new RegionRuntime([OrtRegionBackend.Cpu(1)]), default, FxBinding.DesktopRegionBytes, training: gradients));
        int calls = gradients ? 3 : 2;
        await DelegationFixture.Run(archive, model, digest, gradients, executor, calls, default, installation: installation);
        if (executor.Calls != calls) throw new InvalidDataException("Unexpected number of delegated calls.");
        if (executor.BackwardCalls != (gradients ? 1 : 0))
            throw new InvalidDataException("The isolated worker and host disagree on the gradient phase.");
        Console.WriteLine("PASS desktop worker. Approved file, NPY input, remote gate and selected region, verified NPY outputs.");
    }

    internal static async Task Interruptions(string archive, byte[] model, string digest)
    {
        using var cancel = new CancellationTokenSource();
        var abort = new CancelOnCall(cancel);
        try
        {
            await DelegationFixture.Run(archive, model, digest, false, abort, 2, cancel.Token);
            throw new InvalidDataException("A cancelled invocation returned a result.");
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested && abort.Calls == 1)
        {
            Console.WriteLine("PASS cancellation during first worker callback, no replay or result.");
        }

        // A second launch in the same process must acquire the worker slot again.
        using var budget = new CancellationTokenSource(TimeSpan.FromMinutes(6));
        var observed = new ObservedExecutor(new FxRegionExecutor(
            new RegionRuntime([OrtRegionBackend.Cpu(1)]), default, FxTensor.MaximumBytes));
        try
        {
            await DelegationFixture.Run(archive, model, digest, false, observed, 1, budget.Token);
            throw new InvalidDataException("A second region exceeded the call budget.");
        }
        catch (InvalidDataException ex) when (ex.Message == "FX call quota exhausted." && observed.Calls == 1)
        {
            Console.WriteLine("PASS fresh worker after cancellation, second callback blocked by call budget.");
        }
    }

    private sealed class CancelOnCall(CancellationTokenSource source) : IFxExecutor
    {
        internal int Calls { get; private set; }

        public IReadOnlyList<FxTensor> Execute(FxRegion region, IReadOnlyList<FxTensor> inputs, CancellationToken ct)
        {
            ++Calls;
            source.Cancel();
            ct.ThrowIfCancellationRequested();
            throw new InvalidOperationException("The broker lost the request cancellation token.");
        }
    }
}
