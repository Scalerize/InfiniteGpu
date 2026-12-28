using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Android.Content;
using Android.OS;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;

namespace InfiniteGPU.Mobile.Diagnostics;

internal static class HardwareProbe
{
    internal static string Run()
    {
        var report = new StringBuilder("InfiniteGPU 2.0.0.0 · test local 3\n");
        report.Append($"Android {(int)Build.VERSION.SdkInt} · {RuntimeInformation.ProcessArchitecture}");
        if (OperatingSystem.IsAndroidVersionAtLeast(31)) report.Append($" · {Build.SocModel}");
        report.AppendLine();
        Snapshot(report);
        var op = new Convolution(2, 1, false, [], [], []);
        var input = Vulkan.ConvolutionSample.Input;
        var filter = Vulkan.ConvolutionSample.Filter;
        var expected = Vulkan.ConvolutionSample.Expected;
        report.AppendLine().AppendLine("Convolution 3 × 3 · filtre 2 × 2");
        report.AppendLine("Durées avec compilation, en millisecondes");
        bool valid = Measure(report, "CPU · FP32", expected, () =>
        {
            var graph = new Runtime.TensorRegion([new(ScalarType.Float32, [1, 1, 3, 3]), new(ScalarType.Float32, [1, 1, 2, 2])],
                [new(op, [0, 1])], [2], 4096);
            var result = new RegionRuntime([OrtRegionBackend.Cpu(1)]).Execute(graph,
                [MemoryMarshal.AsBytes(input.AsSpan()).ToArray(), MemoryMarshal.AsBytes(filter.AsSpan()).ToArray()],
                new(Processor.Cpu, false), default);
            return MemoryMarshal.Cast<byte, float>(result.Tensors.Single()).ToArray();
        });
        if (!valid) report.AppendLine("Référence CPU indisponible. Comparaison avec les valeurs analytiques.");
        if (!OperatingSystem.IsAndroidVersionAtLeast(29))
            report.AppendLine("La sélection de pilote requiert Android 10.");
        else
        {
            try
            {
                var devices = NnapiConvolution.Discover();
                if (devices.Count == 0) report.AppendLine("Aucun pilote NNAPI.");
                foreach (var device in devices)
                {
                    var kind = device.Type switch
                    {
                        2 => "CPU", 3 => "GPU", 4 => "Accélérateur, NPU non confirmé", _ => "Type inconnu"
                    };
                    report.AppendLine().AppendLine($"{kind} · {device.Name} · niveau {device.FeatureLevel}");
                    report.AppendLine($"Version du pilote · {device.Version}");
                    Measure(report, "FP32", expected, () => NnapiConvolution.Execute(device, op, input, filter, false));
                    Measure(report, "INT8", expected, () => NnapiConvolution.Execute(device, op, input, filter, true));
                }
            }
            catch (Exception ex) { report.AppendLine($"Inventaire NNAPI indisponible · {Describe(ex)}"); }
        }
        report.AppendLine().AppendLine("GPU · Vulkan · FP32");
        try
        {
            var gpu = Vulkan.VulkanProbe.Run(op, input, filter);
            bool matches = gpu.Output.AsSpan().SequenceEqual(expected);
            report.AppendLine(gpu.Device);
            report.AppendLine($"Convolution · {(matches ? "OK" : "écart")} · {gpu.ElapsedMs:F2} ms · [{string.Join(", ", gpu.Output)}]");
        }
        catch (Vulkan.VulkanProbeException error) { report.AppendLine(error.Message); }
        catch (Exception error) { report.AppendLine($"Vulkan indisponible · {Describe(error)}"); }

        report.AppendLine().AppendLine(SamsungRuntime.Describe());
        report.AppendLine("NPU · aucune exécution confirmée.");
        report.AppendLine();
        Snapshot(report);
        return report.ToString().TrimEnd();
    }

    private static bool Measure(StringBuilder report, string name, float[] expected, Func<float[]> run)
    {
        long start = Stopwatch.GetTimestamp();
        try
        {
            var result = run();
            var elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            bool valid = result.AsSpan().SequenceEqual(expected);
            report.AppendLine($"{name} · {(valid ? "OK" : "écart")} · {elapsed:F2} ms · [{string.Join(", ", result)}]");
            return valid;
        }
        catch (Exception ex)
        {
            report.AppendLine($"{name} · {Describe(ex)}");
            return false;
        }
    }

    // Avoid exposing filesystem paths, identifiers or exception stacks in a report copied by the user.
    private static string Describe(Exception error) => error switch
    {
        InvalidOperationException e when e.Message.StartsWith("NNAPI ", StringComparison.Ordinal) => e.Message,
        NotSupportedException e when e.Message.StartsWith("INT8", StringComparison.Ordinal) ||
            e.Message.StartsWith("Convolution", StringComparison.Ordinal) => e.Message,
        _ => error.GetBaseException().GetType().Name
    };

    private static void Snapshot(StringBuilder report)
    {
        var context = Android.App.Application.Context;
        var battery = context.GetSystemService(Context.BatteryService) as BatteryManager;
        int? charge = battery?.GetIntProperty((int)BatteryProperty.Capacity);
        if (charge is >= 0 and <= 100) report.Append($"Batterie {charge}% · ");
        if (OperatingSystem.IsAndroidVersionAtLeast(29) && context.GetSystemService(Context.PowerService) is PowerManager power)
            report.Append($"Thermique {power.CurrentThermalStatus} · ");
        report.AppendLine($"PSS {Android.OS.Debug.Pss / 1024.0:F1} Mio");
    }
}
