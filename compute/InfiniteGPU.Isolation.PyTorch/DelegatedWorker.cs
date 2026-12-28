using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.Runtime.PyTorch;

namespace InfiniteGPU.Desktop.Services.Partitioning;

/// <summary>Launch one disposable interpreter. Only the trusted host has a session, network or execution policy.</summary>
[SupportedOSPlatform("windows")]
internal static class DelegatedWorker
{
    private static readonly SemaphoreSlim Slot = new(1, 1);

    internal static async Task<byte[]> RunAsync(string installation, string capture, string digest,
        Action<string, CancellationToken> stage, Func<string, CancellationToken, Task<byte[]>> readResult,
        IFxExecutor executor, int maxCalls, CancellationToken ct, bool gradients = false, bool saveState = false,
        bool disableCompilation = false)
    {
        ArgumentNullException.ThrowIfNull(executor);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxCalls);
        await Slot.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromMinutes(6));
            var token = timeout.Token;
            // Staging, verification and profile cleanup must all stay off the UI thread.
            return await Task.Run(async () =>
            {
                string path = Path.Combine(installation, "Python", "InfiniteGPU.Python.Worker.exe");
                if (!File.Exists(path) || !File.Exists(capture))
                    throw new NotSupportedException("Install the desktop runtime for delegated Python models.");
                using var profile = new WorkerProfile();
                using var worker = new WorkerImage(path, profile.Identity);
                using var runtime = new WorkerImage(capture, profile.Identity, capture: true, ct: token);
                stage(profile.Temporary, token);
                token.ThrowIfCancellationRequested();
                var start = new ProcessStartInfo();
                WorkerEnvironment.Configure(start, training: false);
                var env = start.Environment;
                env["INFINITEGPU_CAPTURE_IMAGE"] = runtime.DirectoryPath;
                env["INFINITEGPU_MODULE_SHA256"] = digest;
                env["INFINITEGPU_FX_GRADIENTS"] = gradients ? "1" : "0";
                env["INFINITEGPU_FX_STATE"] = saveState && gradients ? "1" : "0";
                env["USERNAME"] = env["USER"] = "bridge";
                env["OMP_NUM_THREADS"] = env["MKL_NUM_THREADS"] = "1";
                env["TORCH_DEVICE_BACKEND_AUTOLOAD"] = "0";
                if (disableCompilation) env["TORCH_COMPILE_DISABLE"] = "1";
                env["TORCHINDUCTOR_CACHE_DIR"] = profile.Temporary;
                env["HOME"] = env["USERPROFILE"] = profile.Temporary;
                env["PATH"] = runtime.DirectoryPath + ";" + Environment.SystemDirectory;
                await Execute(profile, worker, env, executor, maxCalls, token).ConfigureAwait(false);
                return await readResult(Path.Combine(profile.Temporary, "out"), token).ConfigureAwait(false);
            }, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("The delegated model exceeded its execution deadline.");
        }
        finally { Slot.Release(); }
    }

    private static async Task Execute(WorkerProfile profile, WorkerImage worker, IDictionary<string, string?> env,
        IFxExecutor executor, int maxCalls, CancellationToken token)
    {
        using var responses = Channel(PipeDirection.Out);
        using var requests = Channel(PipeDirection.In);
        using var errors = Channel(PipeDirection.In);
        var (process, job) = SandboxLaunch.Start(profile, worker, env, 4L << 30,
            responses, requests, errors, decoder: false);
        using (process)
        using (job)
        using (token.Register(static handle => ((IDisposable)handle!).Dispose(), job))
        {
            var gate = new VerifiedCalls(executor);
            var drain = errors.CopyToAsync(Stream.Null, CancellationToken.None);
            var broker = FxPipeBroker.ServeAsync(requests, responses, gate, maxCalls, token);
            try
            {
                var exit = process.WaitForExitAsync(token);
                if (await Task.WhenAny(broker, exit).ConfigureAwait(false) == broker)
                    await broker.ConfigureAwait(false);
                await exit.ConfigureAwait(false);
                await broker.ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (process.ExitCode == 3 || process.ExitCode == 0 && gate.Count == 0)
                    throw new NotSupportedException("No compatible delegated model execution was available.");
                if (process.ExitCode != 0) throw new InvalidDataException("The isolated Python model failed.");
            }
            catch (Exception) when (token.IsCancellationRequested) { throw new OperationCanceledException(token); }
            finally
            {
                job.Dispose();
                if (!process.WaitForExit(5000)) throw new TimeoutException("The isolated Python worker did not exit.");
                responses.Dispose();
                requests.Dispose();
                await drain.ConfigureAwait(false);
                // Observe a broker fault caused by cancellation, even when the process exited first.
                await broker.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
    }

    private static AnonymousPipeServerStream Channel(PipeDirection direction) =>
        new(direction, HandleInheritability.Inheritable, 65536);

    private sealed class VerifiedCalls(IFxExecutor executor) : IFxExecutor
    {
        internal int Count { get; private set; }

        public IReadOnlyList<FxTensor> Execute(FxRegion region, IReadOnlyList<FxTensor> inputs, CancellationToken ct)
        {
            var result = executor.Execute(region, inputs, ct);
            ++Count;
            return result;
        }
    }
}
