using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.LiteRT;

namespace InfiniteGPU.Mobile.Bridge;

/// <summary>Drivers installed with the APK. No library name or path comes from a worker offer or Binder.</summary>
internal readonly struct AndroidExecutionTargets
{
    private const string Kernel = "/libig_region_kernel.so";
    private readonly string? _nativeDirectory;
    private readonly bool _allowNpu;

    private AndroidExecutionTargets(string directory, int sdk)
    {
        _nativeDirectory = directory;
        _allowNpu = sdk >= 31;
    }

    // The managed host gets these values from ApplicationInfo. The native service only knows
    // its own loaded image, so also reject linker paths into base or split APKs independently.
    internal static AndroidExecutionTargets FromInstaller(string? directory, bool extracted, int sdk)
    {
        if (!extracted || sdk < 29 || directory is not { Length: > 0 and < 4096 } ||
            !directory.EndsWith("/lib/arm64", StringComparison.Ordinal)) return default;
        var parts = directory.Split('/');
        if (parts is not ["", "data", "app", _, .., "lib", "arm64"] &&
            !(parts is ["", "mnt", "expand", var volume, "app", _, .., "lib", "arm64"] &&
              Guid.TryParseExact(volume, "D", out _))) return default;
        foreach (var part in parts.AsSpan(1))
            if (part is "" or "." or ".." || part.EndsWith(".apk", StringComparison.OrdinalIgnoreCase) ||
                !part.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or '~' or '='))
                return default;
        return new(directory, sdk);
    }

    internal static AndroidExecutionTargets FromKernelImage(string? image) =>
        image?.EndsWith(Kernel, StringComparison.Ordinal) == true
            ? FromInstaller(image[..^Kernel.Length], true, 37) : default;

    // Absence of a requested set is for local discovery. An empty set authorizes no probes.
    internal IEnumerable<IRegionBackend> Create(Func<bool> allowed, ExecutionTarget[]? requested = null,
        string? renderer = null, TensorRegion? region = null)
    {
        bool Requested(ExecutionTarget target) => requested == null || requested.Contains(target);

        if (!allowed()) yield break;
        if (renderer != null && Requested(new(Processor.Gpu, "Vulkan")))
        {
            if (region == null) yield return new VulkanMatrixBackend(renderer, allowed);
            else if (PhoneConvolution.Matches(region)) yield return PhoneConvolution.Vulkan(renderer, allowed);
            else if (VulkanMatrixBackend.ForProbe(renderer, allowed, region) is { } matrix) yield return matrix;
        }
        if (requested == null || requested.Any(t => t.Processor == Processor.Npu && t.Provider != "LiteRT"))
            foreach (var backend in AndroidOrtTargets.Create(allowed))
                if (allowed() && Requested(backend.Target)) yield return backend;

        if (_nativeDirectory == null || region != null && !LiteModel.SupportsLayout(region)) yield break;
        if (allowed() && Requested(new(Processor.Gpu, "LiteRT")))
            yield return new LiteRtRegionBackend(Processor.Gpu, allowed, _nativeDirectory);
        if (_allowNpu && allowed() && Requested(new(Processor.Npu, "LiteRT")))
            yield return new LiteRtRegionBackend(Processor.Npu, allowed, _nativeDirectory);
    }
}
