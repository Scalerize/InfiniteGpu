namespace InfiniteGPU.Desktop.Services;

public sealed record GpuInfosDto(string? Name = null, string? Vendor = null, double? BudgetGb = null,
    double? AvailableGb = null, double? Gflops = null, int? AdapterIndex = null, long? AdapterLuid = null);

public sealed record NpuInfosDto(string Name, string Provider, string Vendor, double? Gflops);
