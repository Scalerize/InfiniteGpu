using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace InfiniteGPU.Desktop.Services;

internal sealed record CapturedFiles(byte[] Training, byte[] Optimizer, byte[] Checkpoint);
internal sealed record CapturedProgram(byte[] Graph, byte[] Manifest, CapturedFiles? Files = null,
    JsonElement? Processor = null, byte[][]? PrivateTensors = null);
internal sealed record CaptureChoice(string Task, string ClassName);
internal sealed class SamplingRateException() : NotSupportedException("The selected processor requires a different sample rate.");
internal sealed class CaptureSelectionException : NotSupportedException
{
    internal IReadOnlyList<CaptureChoice> Choices { get; }

    internal CaptureSelectionException(CaptureChoice[] choices)
        : base("Choose a model head available in this checkpoint.")
    {
        if (choices.Length is < 1 or > 32 || choices.Distinct().Count() != choices.Length ||
            choices.Any(c => c is not { Task.Length: > 0 and <= 96, ClassName.Length: > 0 and <= 96 } ||
                !Regex.IsMatch(c.Task, @"\A[a-z0-9][a-z0-9_-]*\z", RegexOptions.NonBacktracking) ||
                !Regex.IsMatch(c.ClassName, @"\A[A-Za-z][A-Za-z0-9_]*\z", RegexOptions.NonBacktracking)))
            throw new InvalidDataException("Invalid checkpoint selection.");
        Choices = Array.AsReadOnly(choices);
    }
}

/// <summary>One capture per PC. The single child has no capabilities, no account token and no network.</summary>
internal static class CaptureWorker
{
    private static readonly SemaphoreSlim Slot = new(1, 1);
    private sealed record Reply(bool Ok, string? Code, string? Manifest, string? Model, CaptureChoice[]? Choices,
        JsonElement? Processor, string? Text, string? Selection, JsonElement? Diagnostic);

    [SupportedOSPlatform("windows")]
    internal static Task<CapturedProgram> RunAsync(Action<string> prepare, long maxGraphBytes,
        CancellationToken ct, bool training = false, LocalModuleApproval? approval = null, bool media = false) =>
        RunCoreAsync(prepare, approval, async (folder, reply, token) =>
        {
            if (training && reply.Processor != null) throw new InvalidDataException("Unexpected processor output.");
            var program = await ReadProgramAsync(folder, maxGraphBytes, training, token).ConfigureAwait(false);
            byte[][]? tensors = media
                ? await ReadPrivateTensorsAsync(folder, reply.Processor, token).ConfigureAwait(false) : null;
            return program with { Processor = reply.Processor, PrivateTensors = tensors };
        }, ct);

    [SupportedOSPlatform("windows")]
    internal static Task<T> RunLocalAsync<T>(Action<string> prepare, LocalModuleApproval approval,
        Func<string, CancellationToken, Task<T>> readResult, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(approval);
        return RunCoreAsync(prepare, approval, (folder, _, token) => readResult(folder, token), ct);
    }

    [SupportedOSPlatform("windows")]
    internal static Task<byte[]> SelectTrainingAsync(Action<string> prepare, CancellationToken ct,
        LocalModuleApproval? approval = null) =>
        RunCoreAsync(prepare, approval is { Dynamic: true } ? throw new InvalidDataException() : approval,
            static (folder, _, token) =>
            CaptureFiles.ReadAsync(Path.Combine(folder, "selection.json"), 4 << 20, token), ct, selection: true);

    [SupportedOSPlatform("windows")]
    internal static Task<string> DecodeAsync(Action<string> prepare, CancellationToken ct) =>
        RunCoreAsync(prepare, null, static (_, reply, _) => Task.FromResult(reply.Text!), ct, decodeText: true);

    [SupportedOSPlatform("windows")]
    private static async Task<T> RunCoreAsync<T>(Action<string> prepare, LocalModuleApproval? approval,
        Func<string, Reply, CancellationToken, Task<T>> readResult, CancellationToken ct, bool decodeText = false,
        bool selection = false)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        await Slot.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromMinutes(6));
            var token = timeout.Token;
            using var worker = await Task.Run(() =>
                AppContainerWorker.StartCapture(4L << 30, prepare, token, approval, decodeText), token).ConfigureAwait(false);
            using var cancel = token.Register(static state => ((AppContainerWorker)state!).Stop(), worker);
            var report = ReadReportAsync(worker.Output, token);
            // Do not log model-controlled output, paths, or library diagnostics.
            var errors = worker.Error.CopyToAsync(Stream.Null, token);
            await Task.WhenAll(worker.Process.WaitForExitAsync(token), report, errors).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            var reply = await report.ConfigureAwait(false);
            if (decodeText)
            {
                if (worker.Process.ExitCode != 0 ||
                    reply is not { Ok: true, Text.Length: <= 131072, Processor: null, Model: null, Manifest: null, Selection: null })
                    throw new InvalidDataException("This vocabulary could not decode the generated token IDs.");
                return await readResult(worker.TempDirectory, reply, token).ConfigureAwait(false);
            }
            if (worker.Process.ExitCode != 0 && approval == null && reply is { Ok: false, Code: "sampling_rate_mismatch" })
                throw new SamplingRateException();
            if (worker.Process.ExitCode != 0 && approval == null &&
                reply is { Ok: false, Code: "task_selection_required", Choices: { } choices })
                throw new CaptureSelectionException(choices);
            if (worker.Process.ExitCode != 0 && approval == null && reply is { Ok: false, Diagnostic: { } description })
                throw new CaptureIssue(CaptureDiagnostic.Read(description, reply.Code), reply.Code);
            string dir = Path.Combine(worker.TempDirectory, "out");
            if (selection)
            {
                if (worker.Process.ExitCode != 0 || approval?.Dynamic == true || reply is not
                        { Ok: true, Selection: "selection.json", Manifest: null, Text: null, Processor: null, Model: null })
                    throw new NotSupportedException("The selected model does not expose suitable trainable parameters.");
                CaptureFiles.RequireLocalPath(Path.Combine(dir, "selection.json"));
                return await readResult(dir, reply, token).ConfigureAwait(false);
            }
            if (worker.Process.ExitCode != 0 || reply is not { Ok: true, Manifest: "manifest.json", Selection: null } ||
                reply.Model != (approval?.Dynamic == true ? null : "model.onnx"))
                throw new NotSupportedException(reply?.Code switch
                {
                    "invalid_weights" => "The checkpoint does not match the model configuration.",
                    "invalid_generation" or "unsupported_generation" =>
                        "This checkpoint does not expose a compatible text generator.",
                    "limit_exceeded" => "The capture exceeded this PC's resource limit.",
                    "invalid_forecast" => CaptureDiagnostic.ForecastMessage,
                    "unsupported_guard" => CaptureDiagnostic.GuardMessage,
                    _ => "The installed library could not export this model."
                });
            CaptureFiles.RequireLocalPath(Path.Combine(dir, "manifest.json"));
            if (approval != null && reply.Processor != null) throw new InvalidDataException("Unexpected processor output.");
            return await readResult(dir, reply, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("Timed out while importing this model.");
        }
        finally { Slot.Release(); }
    }

    [SupportedOSPlatform("windows")]
    private static async Task<byte[][]> ReadPrivateTensorsAsync(string folder, JsonElement? result, CancellationToken ct)
    {
        if (result is not { ValueKind: JsonValueKind.Object } data ||
            !data.TryGetProperty("tensors", out var entries) || entries.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Missing preprocessed inputs.");
        int count = entries.EnumerateObject().Count();
        if (count is < 1 or > 8) throw new InvalidDataException("Invalid input tensor count.");
        var buffers = new byte[count][];
        long remaining = 32L << 20;
        for (int i = 0; i < count; ++i)
        {
            string name = FormattableString.Invariant($"processor{i:000}.bin");
            buffers[i] = await CaptureFiles.ReadAsync(Path.Combine(folder, name), remaining, ct).ConfigureAwait(false);
            remaining -= buffers[i].Length;
        }
        return buffers;
    }

    private static async Task<Reply?> ReadReportAsync(Stream stream, CancellationToken ct)
    {
        var buffer = new byte[(128 << 10) + 1];
        int length = await stream.ReadAtLeastAsync(buffer, buffer.Length, false, ct).ConfigureAwait(false);
        if (length == buffer.Length)
        {
            await stream.CopyToAsync(Stream.Null, ct).ConfigureAwait(false);
            return null;
        }
        if (length == 0) return null;
        return JsonSerializer.Deserialize<Reply>(buffer.AsSpan(0, length), CaptureDiagnostic.Protocol);
    }

    [SupportedOSPlatform("windows")]
    private static async Task<CapturedProgram> ReadProgramAsync(string dir, long maxGraphBytes, bool training, CancellationToken ct)
    {
        var proof = await CaptureFiles.ReadAsync(Path.Combine(dir, "manifest.json"), 32 << 20, ct).ConfigureAwait(false);
        var graph = await CaptureFiles.ReadAsync(Path.Combine(dir, "model.onnx"), maxGraphBytes, ct).ConfigureAwait(false);
        if (!training) return new(graph, proof);
        // The sizes are bounded independently of a model-supplied manifest.
        long remaining = (512L << 20) - graph.Length;
        async Task<byte[]> Artifact(string name)
        {
            long maximum = Math.Min(maxGraphBytes, remaining);
            var bytes = await CaptureFiles.ReadAsync(Path.Combine(dir, name), maximum, ct).ConfigureAwait(false);
            remaining -= bytes.Length;
            return bytes;
        }
        return new(graph, proof, new(await Artifact("training.onnx").ConfigureAwait(false),
            await Artifact("optimizer.onnx").ConfigureAwait(false), await Artifact("initial.ckpt").ConfigureAwait(false)));
    }
}
