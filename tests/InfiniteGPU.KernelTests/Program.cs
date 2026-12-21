using System.Diagnostics;
using System.Text.Json;
using InfiniteGPU.KernelTests;
using static TorchSharp.torch;

using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(6));
Console.CancelKeyPress += (_, cancel) => { cancel.Cancel = true; timeout.Cancel(); };
if (args is ["batch-checks"])
{
    timeout.CancelAfter(TimeSpan.FromSeconds(30));
    await BatchChecks.RunAsync(timeout.Token);
    return;
}
int threads = args is ["batch-model", _, _, _, _, _, _, var requested] ? int.Parse(requested) : 1;
if (threads is < 1 or > 4) throw new ArgumentOutOfRangeException(nameof(threads));
set_num_threads(threads);
set_num_interop_threads(1);
manual_seed(627);
var initialTensors = Tensor.TotalCount;
if (args is ["attention"]) AttentionBench.Run(timeout.Token);
else if (args is ["prefix"]) PrefixAttentionChecks.Run(timeout.Token);
else if (args is ["prefill", var weights, var size, var chunk, var layers, var bytes, var runs])
    await PrefillBenchmark.RunAsync(weights, int.Parse(size), int.Parse(chunk), int.Parse(layers), int.Parse(bytes),
        int.Parse(runs), timeout.Token);
else if (args is ["bf16", var width, var height, var count, var repeats])
    BFloatBench.Run(int.Parse(width), int.Parse(height), int.Parse(count), int.Parse(repeats), timeout.Token);
else if (args is ["bf16-training", var hf]) await BFloatTraining.RunAsync(hf, timeout.Token);
else if (args is ["batch-model", var model, var stages, var rows, var tokens, var trials, var windows, _])
    await BatchBenchmark.RunAsync(model, int.Parse(stages), int.Parse(rows), int.Parse(tokens), int.Parse(trials),
        windows.Split(',').Select(int.Parse).ToArray(), threads, timeout.Token);
else if (args is ["checks", var path]) await KernelChecks.RunAsync(path, timeout.Token);
else if (args is ["endurance", var source]) await KernelChecks.EnduranceAsync(source, timeout.Token);
else if (args is [var mode, var directory, var output]) await StageBench.RunAsync(mode, directory, output, timeout.Token);
else throw new ArgumentException("Expected attention, prefix, prefill <model> <tokens> <chunk> <layers> <weight bytes> <trials>, bf16 <width> <rows> <tokens> <passes>, bf16-training <model>, batch-checks, batch-model <model> <stages> <rows> <tokens> <trials> <windows> <threads>, <checks|endurance> <model> or <decode|generation|training|stability> <model> <report folder>.");
using var process = Process.GetCurrentProcess();
Console.WriteLine(JsonSerializer.Serialize(new
{
    peakWorkingBytes = process.PeakWorkingSet64,
    privateBytes = process.PrivateMemorySize64,
    managedBytes = GC.GetTotalAllocatedBytes(),
    peakTensors = Tensor.PeakCount,
    residualTensors = Tensor.TotalCount - initialTensors
}));
if (process.PeakWorkingSet64 > 1L << 30)
    throw new InvalidOperationException("Kernel test exceeded its working set target.");
if (Tensor.TotalCount != initialTensors)
    throw new InvalidOperationException("The released stage still owns native tensors.");
