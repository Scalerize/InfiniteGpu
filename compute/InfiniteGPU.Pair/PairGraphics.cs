using InfiniteGPU.Language.Transformer;
#if DIRECTX
using InfiniteGPU.Desktop.Services;
using InfiniteGPU.DirectX;
using static TorchSharp.torch;
#endif

namespace InfiniteGPU.Pair;

internal sealed record GraphicsReport(string Adapter, string? Vendor, int BudgetMiB, long MatrixBytes, long ReservedBytes,
    int Matrices, long Forward, long Backward, string? Failure, bool Verified);

internal sealed class PairGraphics(IFrozenLinearDevice device, Func<GraphicsReport> report) : IDisposable
{
    internal IFrozenLinearDevice Device => device;
    internal GraphicsReport Report() => report();
    public void Dispose() => (device as IDisposable)?.Dispose();

    internal static PairGraphics Open(bool allowAnyVendor, bool pilot)
    {
#if DIRECTX
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
        {
            foreach (var adapter in WindowsAdapter.Enumerate(-2)
                         .Where(x => (allowAnyVendor || x.Info.Vendor == "AMD") && x.Info.AvailableGb >= 0.125)
                         .OrderByDescending(x => x.Info.AvailableGb))
            {
                int budget = Math.Min(pilot ? 192 : 1536, (int)(adapter.Info.AvailableGb!.Value * 512));
                Console.WriteLine($"GPU : {adapter.Info.Name}. Budget des buffers : {budget} Mio.");
                try
                {
                    Probe(adapter.Luid);
                    return Start(adapter, budget);
                }
                catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
                {
                    Console.Error.WriteLine($"Echec du test du pilote graphique ({ex.GetType().Name}).");
                }
            }
        }
#endif
        Console.Error.WriteLine("Impossible de valider un GPU DirectX 12 compatible avec cet essai. Aucun repli CPU silencieux.");
        throw new PlatformNotSupportedException();
    }

#if DIRECTX
    [System.Runtime.Versioning.SupportedOSPlatform("windows10.0.19041")]
    private static void Probe(long luid)
    {
        using var probe = DirectXProjection.Open(luid, 16L << 20);
        using var scope = NewDisposeScope();
        using var noGrad = no_grad();
        // Exercise BF16 decoding, prefill and input gradients without consuming the adapter seed.
        var weight = arange(1024 * 512, dtype: ScalarType.Float32).view(1024, 512).mul_(0.3).sin_().mul_(0.01)
            .to_type(ScalarType.BFloat16);
        var input = arange(5 * 512, dtype: ScalarType.Float32).view(5, 512).mul_(0.07).cos_()
            .to_type(ScalarType.BFloat16);
        var first = input.narrow(0, 0, 1);
        var reference = input.to_type(ScalarType.Float32).mm(weight.to_type(ScalarType.Float32).transpose(0, 1));
        if (!probe.TryForward(input, weight, out var output) ||
            !output.to_type(ScalarType.Float32).allclose(reference, 0.01, 0.002) ||
            !probe.TryForward(first, weight, out var token) ||
            !token.to_type(ScalarType.Float32).allclose(reference.narrow(0, 0, 1), 0.01, 0.002) ||
            !probe.TryBackward(output, weight, out var gradient) ||
            !gradient.to_type(ScalarType.Float32).allclose(output.to_type(ScalarType.Float32)
                .mm(weight.to_type(ScalarType.Float32)), 0.01, 0.002))
            throw new ArithmeticException("The selected adapter failed the BF16 check.");
        Console.WriteLine("Calcul GPU verifie. Prefill, token et gradient BF16 compares au CPU.");
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows10.0.19041")]
    private static PairGraphics Start(AdapterSnapshot adapter, int budget)
    {
        var dx = DirectXProjection.Open(adapter.Luid, (long)budget << 20);
        return new(dx, () =>
        {
            bool verified = dx.Failure == null && dx.ForwardCalls > 0 && dx.BackwardCalls > 0 &&
                dx.ReservedBytes <= (long)budget << 20 && dx.MatrixBytes > 0 && dx.Luid == adapter.Luid;
            Console.WriteLine($"GPU Qwen : {dx.ForwardCalls} projections, {dx.BackwardCalls} gradients. Verification : {verified}.");
            return new(dx.Name, adapter.Info.Vendor, budget, dx.MatrixBytes, dx.ReservedBytes,
                dx.CachedMatrices, dx.ForwardCalls, dx.BackwardCalls, dx.Failure, verified);
        });
    }
#endif
}
