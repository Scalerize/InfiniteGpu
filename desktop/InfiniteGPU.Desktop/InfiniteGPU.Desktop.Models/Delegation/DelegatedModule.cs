using System;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.Desktop.Services.Partitioning;

/// <summary>Runs Python control flow on the sender and delegates tensor work through the task session.</summary>
internal static class DelegatedModule
{
    private sealed record TrainingStep(LocalModuleBundle? Next, byte[]? Archive);

    internal static bool IsAvailable => OperatingSystem.IsWindows() &&
        RuntimeInformation.ProcessArchitecture == Architecture.X64 &&
        File.Exists(Path.Combine(AppContext.BaseDirectory, "Python", "InfiniteGPU.Python.Worker.exe")) &&
        File.Exists(CaptureImage.Package(AppContext.BaseDirectory));

    internal static async Task<byte[]> TrainAsync(LocalModuleBundle batch, IFxExecutor executor,
        int maxCalls, int epochs, float learningRate, CancellationToken ct)
    {
        if (epochs < 1 || epochs > maxCalls / 2 || !batch.Gradients) throw new InvalidDataException();
        // Only the sender changes the weights. The compute grants cover pure tensor regions.
        var updates = new TrainingStepTransaction<TrainingStep>(epochs, Processor.Cpu,
            TrainingCapabilities.WeightUpdate | TrainingCapabilities.Checkpoint);
        for (int i = 1; ; i++)
        {
            ct.ThrowIfCancellationRequested();
            var fingerprint = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
                new { batch.RequestSha256, batch.SourceSha256, batch.Files, learningRate })));
            var step = await updates.CommitAsync(i, fingerprint,
                token => StageAsync(batch, i == epochs, token), ct).ConfigureAwait(false);
            if (step.Archive != null) return step.Archive;
            batch = step.Next ?? throw new InvalidDataException("Missing committed weights.");
        }

        async Task<TrainingStep> StageAsync(LocalModuleBundle current, bool final, CancellationToken token)
        {
            var archive = await RunAsync(current, executor, maxCalls, token, learningRate).ConfigureAwait(false);
            if (final) return new(null, archive);
            using var zip = new ZipArchive(new MemoryStream(archive, writable: false), ZipArchiveMode.Read);
            var entry = zip.GetEntry("state.safetensors") ?? throw new InvalidDataException();
            if (entry.Length is < 10 or > LocalModuleBundle.MaximumResultBytes) throw new InvalidDataException();
            using var input = entry.Open();
            var state = new byte[entry.Length];
            await input.ReadExactlyAsync(state, token).ConfigureAwait(false);
            return new(await current.ContinueTrainingAsync(state, token).ConfigureAwait(false), null);
        }
    }

    internal static Task<byte[]> RunAsync(LocalModuleBundle bundle, IFxExecutor executor, int maxCalls, CancellationToken ct,
        float? learningRate = null)
    {
        ArgumentNullException.ThrowIfNull(bundle);
        if (!bundle.Dynamic)
            throw new NotSupportedException("Python delegation requires a dynamic task.");
        if (learningRate.HasValue && (!bundle.Gradients || learningRate is not (>= 1e-10f and <= 1f)))
            throw new InvalidDataException("Invalid training step.");
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        return RunWindowsAsync(bundle, executor, maxCalls, ct, learningRate);
    }

    [SupportedOSPlatform("windows")]
    private static Task<byte[]> RunWindowsAsync(LocalModuleBundle bundle, IFxExecutor executor, int maxCalls,
        CancellationToken ct, float? learningRate)
    {
        var root = AppContext.BaseDirectory;
        return DelegatedWorker.RunAsync(root, CaptureImage.Package(root), bundle.SourceSha256, bundle.Stage,
            ReadResult, executor, maxCalls, ct, gradients: bundle.Gradients, saveState: learningRate.HasValue);

        async Task<byte[]> ReadResult(string folder, CancellationToken token)
        {
            Task<byte[]> Read(string file, long maximum, CancellationToken cancel) =>
                CaptureFiles.ReadAsync(Path.Combine(folder, file), maximum, cancel);
            byte[] proof = await Read("manifest.json", 4 << 20, token).ConfigureAwait(false);
            return await LocalModuleResults.ArchiveAsync(bundle, proof, Read, token, learningRate).ConfigureAwait(false);
        }
    }
}
