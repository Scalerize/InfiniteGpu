using InfiniteGPU.ClientBridge;
using InfiniteGPU.MobileProvider;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.OnnxClusterTests;

/// <summary>A real mobile region worker on the loopback host. A deterministic channel stands in
/// for Android Binder. Only the first channel disconnects, after local admission and download.</summary>
internal sealed class PhoneParticipant : IKernelHost, IKernelChannel
{
    private readonly RegionWorker _worker;
    private readonly bool _interrupt;
    private readonly LocalKernel _cpu = new();
    private readonly CancellationTokenSource _lost = new();
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _receipt = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task? _loop;
    private int _attempts;
    internal LocalHttp Storage { get; }

    internal PhoneParticipant(Uri host, int storagePort, string user, string token, bool interrupt)
    {
        if (host is not { IsLoopback: true, Host: "127.0.0.1", Scheme: "http" }) throw new InvalidOperationException();
        _interrupt = interrupt;
        Storage = new LocalHttp(host.Port, storagePort, provider: true);
        _worker = new RegionWorker(host, PhoneStorage.Name, user, "phone-" + Guid.NewGuid().ToString("N"), token,
            Resources, this, () => new HttpClient(new PhoneStorage(storagePort, Storage)) { BaseAddress = host });
    }

    private static PhoneResources Resources()
    {
        const long gib = 1L << 30;
        return new(8 * gib, 4 * gib, gib, 64 * gib, 40 * gib, 8, 90, true, false, true, true, true, false,
            SharingAllowed: true, Idle: true);
    }

    internal async Task<IAsyncDisposable> ConnectAsync(CancellationToken ct)
    {
        var running = new Registration(this, CancellationTokenSource.CreateLinkedTokenSource(ct));
        try
        {
            _loop = _worker.RunAsync(() => new ShareSettings(1, 1, 1, false, false, 0, 2),
                () => _ready.TrySetResult(), () => _receipt.TrySetResult(), running.Stop.Token);
            await UntilAsync(_ready.Task, ct);
            return running;
        }
        catch
        {
            await running.DisposeAsync();
            throw;
        }
    }

    internal async Task WaitForLossAsync(Task result, CancellationToken ct)
    {
        if (await Task.WhenAny(_loop!, result).WaitAsync(ct) == result)
        {
            await result;
            throw new InvalidDataException("A result was accepted before replacement.");
        }
        await ObserveAsync(ct);
        if (!_lost.IsCancellationRequested || _receipt.Task.IsCompleted || _attempts != 1)
            throw new InvalidDataException("The first phone failed outside the requested interruption.");
    }

    internal async Task WaitForReceiptAsync(CancellationToken ct)
    {
        await UntilAsync(_receipt.Task, ct);
        if (_attempts != 1)
            throw new InvalidDataException("The replacement did not finish one lease.");
    }

    private async Task UntilAsync(Task milestone, CancellationToken ct)
    {
        var ended = await Task.WhenAny(milestone, _loop!).WaitAsync(ct);
        await ended;
        if (!milestone.IsCompletedSuccessfully) throw new InvalidDataException("The phone disconnected early.");
    }

    private async Task ObserveAsync(CancellationToken ct)
    {
        try { if (_loop != null) await _loop; }
        catch (OperationCanceledException) when (_lost.IsCancellationRequested || ct.IsCancellationRequested) { }
    }

    private sealed class Registration(PhoneParticipant phone, CancellationTokenSource lifetime) : IAsyncDisposable
    {
        internal CancellationTokenSource Stop => lifetime;
        public async ValueTask DisposeAsync()
        {
            try
            {
                await lifetime.CancelAsync();
                await phone.ObserveAsync(lifetime.Token);
            }
            finally
            {
                phone.Storage.Dispose();
                phone._lost.Dispose();
                lifetime.Dispose();
            }
        }
    }

    public Task<IKernelChannel> OpenAsync(CancellationToken ct) => Task.FromResult<IKernelChannel>(this);
    public CancellationToken Disconnected => _lost.Token;
    public ValueTask DisposeAsync() => _cpu.DisposeAsync();

    public async Task<RegionResult> ExecuteAsync(KernelCall call, PhoneAcceleration? acceleration, CancellationToken ct)
    {
        if (acceleration != null || call.Limits is not { Gpu: false, Npu: false, Threads: 1 })
            throw new InvalidDataException("Expected one CPU thread.");
        if (call.Region.HasVariableOutputs)
        {
            if (++_attempts != 1 || Storage.Reads != 2 || Storage.Writes != 0)
                throw new InvalidDataException("Expected one admitted graph and one input before calculation.");
            if (_interrupt)
            {
                await _lost.CancelAsync();
                ct.ThrowIfCancellationRequested();
                throw new InvalidOperationException("The live lease was not cancelled with its channel.");
            }
        }
        return await _cpu.ExecuteAsync(call, acceleration, ct);
    }
}
