using InfiniteGPU.Compute.Models;
using InfiniteGPU.HubTests;

namespace InfiniteGPU.KernelTests;

internal static partial class ExpertChecks
{
    internal static async Task GgufAsync(string? output, CancellationToken ct)
    {
        if (output != null) Directory.CreateDirectory(output);
        foreach (var (architecture, type, fused) in new[]
        {
            ("llama", GgmlType.Q4_0, false), ("qwen2moe", GgmlType.Q4_K, false),
            ("qwen3moe", GgmlType.Q6_K, false), ("qwen3moe", GgmlType.MxFp4, true),
            ("llama", GgmlType.NvFp4, true)
        })
        {
            string source = Path.GetTempFileName();
            string target = output == null ? Path.GetTempFileName() : Path.Combine(output, $"{architecture}-{type}.gguf");
            try
            {
                await File.WriteAllBytesAsync(source, GgufExpertFixture.Create(architecture, type, true, fused), ct);
                await File.WriteAllBytesAsync(target, GgufExpertFixture.Create(architecture, type, false, fused), ct);
                var dense = await GgufArchive.OpenAsync(source, 1 << 20, ct);
                var quantized = await GgufArchive.OpenAsync(target, 1 << 20, ct);
                double error = CompareAllExperts(quantized.Config, quantized, 0, ct);
                Console.WriteLine($"{architecture} {type} reference {error:g3}");
                var baseline = await RunAsync(dense.Config, dense, 1, false, ct);
                Compare(baseline, await RunAsync(quantized.Config, quantized, 2, false, ct));
                Compare(baseline, await RunAsync(quantized.Config, quantized, 2, true, ct));
            }
            finally
            {
                File.Delete(source);
                if (output == null) File.Delete(target);
            }
        }
    }
}
