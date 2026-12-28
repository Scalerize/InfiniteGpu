using InfiniteGPU.Runtime;

namespace InfiniteGPU.MobileProvider;

/// <summary>One live engine per registration. Loss of the engine cancels every lease on that registration.</summary>
internal interface IKernelHost
{
    Task<IKernelChannel> OpenAsync(CancellationToken ct);
}

internal interface IKernelChannel : IAsyncDisposable
{
    CancellationToken Disconnected { get; }
    KernelQualification? Qualification => null;
    Task<RegionResult> ExecuteAsync(KernelCall call, PhoneAcceleration? acceleration, CancellationToken ct);
}

/// <summary>In-memory diagnostic and local tests only. Never the fallback for a disconnected Android process.</summary>
internal sealed class LocalKernel : IKernelChannel
{
    public CancellationToken Disconnected => CancellationToken.None;
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    public Task<RegionResult> ExecuteAsync(KernelCall call, PhoneAcceleration? acceleration, CancellationToken ct) =>
        PhoneKernel.ExecuteAsync(call.Region, call.Inputs, call.Limits, acceleration, ct);
}
