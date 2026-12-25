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
int threads = args switch
{
    ["batch-model", _, _, _, _, _, _, var requested] => int.Parse(requested),
    ["training-opt" or "training-opt-reverse", _, _, _, _, _, _, var requested, ..] => int.Parse(requested),
    ["projections" or "matrix", var cores] => int.Parse(cores),
    _ => 1
};
if (threads is < 1 or > 4) throw new ArgumentOutOfRangeException(nameof(threads));
set_num_threads(threads);
set_num_interop_threads(1);
manual_seed(627);
var initialTensors = Tensor.TotalCount;
if (args is ["attention"]) AttentionBench.Run(timeout.Token);
else if (args is ["hybrid"]) HybridChecks.Run(timeout.Token);
else if (args is ["indexed-attention"]) IndexedAttentionChecks.Run(timeout.Token);
else if (args is ["latent-attention"]) await LatentChecks.RunAsync(timeout.Token);
else if (args is ["indexed", var indexedPath]) await IndexedDecoding.RunAsync(indexedPath, timeout.Token);
else if (args is ["prefix"]) PrefixAttentionChecks.Run(timeout.Token);
else if (args is ["matrix", _]) MatrixChecks.Run(threads, timeout.Token);
else if (args is ["training-matrices"]) TrainingMatrices.Run(timeout.Token);
else if (args is ["training-ggml"]) GgmlTraining.Run(timeout.Token);
else if (args is ["training-stacked"]) StackedProjectionChecks.Run();
else if (args is ["training-bytes"]) ByteActivationChecks.Run();
else if (args is ["training-lexical", var lexical]) LexicalChecks.Run(lexical, timeout.Token);
else if (args is ["training-experts", var expertModel]) await ExpertChecks.RunAsync(expertModel, timeout.Token);
else if (args is ["expert-benchmark", var ggufFile]) await ExpertChecks.BenchmarkAsync(ggufFile, timeout.Token);
else if (args is ["training-experts-gguf"] or ["training-experts-gguf", _])
    await ExpertChecks.GgufAsync(args.ElementAtOrDefault(1), timeout.Token);
else if (args is ["training-cancel", var decoder]) await TrainingMatrices.AbortAsync(decoder, timeout.Token);
else if (args is ["training-opt" or "training-opt-reverse", var checkpoint, var items, var blocks, var parts, var updates, var precision, _, .. var variants]
    && variants is [] or ["--stream"] or ["--stream", "--fused"])
    await TrainingBenchmark.RunAsync(checkpoint, int.Parse(items), int.Parse(blocks), int.Parse(parts),
        int.Parse(updates), int.Parse(precision), args[0] == "training-opt-reverse", timeout.Token, variants.Length > 0, variants.Length == 2);
else if (args is ["projections", _]) ProjectionBench.Run(threads, timeout.Token);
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
else throw new ArgumentException("Expected attention, prefix, hybrid, indexed-attention, latent-attention, matrix <threads>, projections <threads>, " +
    "training-matrices, training-ggml, training-stacked, training-lexical <model>, training-experts <model>, expert-benchmark <model.gguf>, " +
    "training-experts-gguf [fixture directory], training-cancel <model>, " +
    "<training-opt|training-opt-reverse> <model> <rows> <layers> <stages> <steps> <weight bytes> <threads> [--stream [--fused]], " +
    "prefill <model> <tokens> <chunk> <layers> <weight bytes> <trials>, bf16 <width> <rows> <tokens> <passes>, " +
    "bf16-training <model>, batch-checks, batch-model <model> <stages> <rows> <tokens> <trials> <windows> <threads>, " +
    "<checks|endurance> <model> or <decode|generation|training|stability> <model> <report folder>.");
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
