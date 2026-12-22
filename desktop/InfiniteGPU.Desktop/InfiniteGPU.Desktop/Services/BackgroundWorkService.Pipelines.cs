using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.Desktop.Services;

public sealed partial class BackgroundWorkService
{
    private async Task<SubmitResultDto> ExecutePipelineAsync(SubtaskDto subtask, Guid leaseId, string auth,
        ExecutionHeartbeat heartbeat, CancellationToken stop)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stop);
        lifetime.CancelAfter(TimeSpan.FromSeconds(_settings.Language.MaxSeconds));
        var ct = lifetime.Token;
        var job = JsonSerializer.Deserialize<PipelineParameters>(subtask.ParametersJson, SerializerOptions)
            ?? throw new InvalidDataException("A model signature is required.");
        var spec = job.Pipeline;
        var limits = spec.Limits ?? new PipelineRuntimeLimits();
        System.ComponentModel.DataAnnotations.Validator.ValidateObject(limits,
            new System.ComponentModel.DataAnnotations.ValidationContext(limits), validateAllProperties: true);
        int maxOutputBytes = limits.MaxOutputMiB << 20;
        using var hub = new HubClient();
        var bundle = await hub.InspectAsync(spec.Model, spec.Revision, ct).ConfigureAwait(false);
        var ram = subtask.ResourceRequirements?.RamBytes ?? 0;
        if (spec.Runtime is not (PipelineBundle.Runtime or PipelineBundle.PreviousRuntime)
            || !PipelineCatalog.Supports(spec.Pipeline, bundle.Architecture)
            || bundle.Revision != spec.Revision || bundle.Bytes != spec.ModelBytes || bundle.RequiredRam > ram
            || ram > _language.MemoryBytes || spec.Outputs.Length != 1)
            throw new InvalidDataException("The selected model does not match the lease or local limits.");
        ct.ThrowIfCancellationRequested();
        using var worker = AppContainerWorker.StartPipeline(_language.MemoryBytes);
        using var kill = ct.Register(worker.Stop);
        // Keep private data out of logs even if a dependency emits a stack trace.
        var discard = worker.Error.CopyToAsync(Stream.Null, ct);
        var root = worker.TempDirectory;
        string model = Directory.CreateDirectory(Path.Combine(root, "model")).FullName;
        await heartbeat.ReportAsync(10, ct);
        var start = Stopwatch.GetTimestamp();
        await Parallel.ForEachAsync(bundle.Files,
            new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = 3 },
            async (file, token) => await hub.DownloadAsync(bundle, file, Path.Combine(model, file.Name), token));
        _transfers.Record(false, bundle.Bytes, Stopwatch.GetElapsedTime(start));
        foreach (var field in spec.Inputs)
        {
            if (field.Kind is not ("image" or "audio") || !job.Inputs.TryGetValue(field.Name, out var value)) continue;
            var reference = value.GetString();
            if (!ArtifactReference.TryParse(reference, out var file) || file.FileType != TaskUploadFileType.Input ||
                file.InputName != field.Name) throw new InvalidDataException("Unexpected file input.");
            var bytes = await _artifacts.DownloadAsync(reference!, auth, ct).ConfigureAwait(false);
            if (bytes.LongLength == 0 || bytes.LongLength > (field.MaxBytes ?? 32L << 20))
                throw new InvalidDataException("File input exceeds size limit.");
            await File.WriteAllBytesAsync(Path.Combine(root, "input." + field.Kind), bytes, ct);
            job.Inputs[field.Name] = JsonSerializer.SerializeToElement(true);
        }
        await heartbeat.ReportAsync(50, ct);
        var request = JsonSerializer.SerializeToUtf8Bytes(new
        {
            threads = _language.Threads, spec.Pipeline, job.Inputs, spec.MaxNewTokens, limits
        }, SerializerOptions);
        if (request.Length >= 64 << 20) throw new InvalidDataException("Model inputs are too large.");
        start = Stopwatch.GetTimestamp();
        await worker.Input.WriteAsync(request, ct);
        await worker.Input.WriteAsync("\n"u8.ToArray(), ct);
        await worker.Input.FlushAsync(ct);
        using var response = await ReadPipelineResponseAsync(worker.Output, maxOutputBytes, ct);
        await worker.Process.WaitForExitAsync(ct);
        await discard;
        var elapsed = Stopwatch.GetElapsedTime(start).TotalSeconds;
        var result = response.RootElement;
        if (worker.Process.ExitCode != 0 || !result.GetProperty("ok").GetBoolean())
            throw new InvalidDataException("The offline model could not produce a result.");
        double active = result.GetProperty("seconds").GetDouble();
        if (!double.IsFinite(active) || active < 0 || active > elapsed)
            throw new InvalidDataException("Invalid inference duration.");
        var working = Math.Min(ram, worker.PeakBytes);
        await heartbeat.ReportAsync(90, ct);
        var output = await PipelineOutputAsync(subtask, spec.Outputs[0], result, maxOutputBytes, auth, ct).ConfigureAwait(false);
        return new SubmitResultDto
        {
            SubtaskId = subtask.Id, LeaseId = leaseId, CompletedAtUtc = DateTimeOffset.UtcNow, Outputs = new[] { output },
            Metrics = new ExecutionMetricsDto
            {
                Device = "cpu", ComputeSeconds = active, DurationSeconds = active, WorkingBytes = working,
                MemoryGBytes = working / 1073741824d,
                InputUnits = result.TryGetProperty("inputUnits", out var input) ? input.GetInt32() : 0,
                OutputUnits = result.TryGetProperty("outputUnits", out var generated) ? generated.GetInt32() : 0
            }
        };
    }

    private static async Task<JsonDocument> ReadPipelineResponseAsync(Stream stream, int maxOutputBytes, CancellationToken ct)
    {
        // The worker wraps binary results as base64 in a JSON envelope.
        long maxResponseBytes = Math.Max(46L << 20, 4L * ((maxOutputBytes + 2) / 3) + 4096);
        using var output = new MemoryStream();
        var block = new byte[65536];
        while (true)
        {
            int length = await stream.ReadAsync(block, ct);
            if (length == 0) break;
            if (output.Length + length > maxResponseBytes + 2)
                throw new InvalidDataException("Pipeline response exceeds output limit.");
            output.Write(block, 0, length);
        }
        return JsonDocument.Parse(output.GetBuffer().AsMemory(0, checked((int)output.Length)));
    }

    private sealed record PipelineOutput(string TensorName, string PayloadType,
        string? Payload = null, string? FileUrl = null, string? Format = null);

    private async Task<PipelineOutput> PipelineOutputAsync(SubtaskDto subtask, ModelField target, JsonElement result,
        int maxOutputBytes, string auth, CancellationToken ct)
    {
        var tensorName = target.Name;
        if (target.Kind == "text")
            return new PipelineOutput(tensorName, "Text", result.GetProperty("text").GetString()
                ?? throw new InvalidDataException("Missing text output."));
        byte[] bytes;
        string format;
        if (target.Kind == "json")
        {
            var json = result.GetProperty("json").GetRawText();
            if (JsonSerializer.SerializeToUtf8Bytes(json).Length < 240000)
                return new PipelineOutput(tensorName, "Json", json);
            bytes = Encoding.UTF8.GetBytes(json);
            format = "json";
        }
        else
        {
            format = result.GetProperty("format").GetString() ?? "";
            if (format is not ("wav" or "png") || format != target.Format)
                throw new InvalidDataException("Unexpected output format.");
            bytes = result.GetProperty("binary").GetBytesFromBase64();
        }
        if (bytes.Length == 0 || bytes.Length > maxOutputBytes) throw new InvalidDataException("Unexpected output size.");
        var upload = await RequestUploadUrlAsync(subtask.TaskId, subtask.Id, target.Name, format,
            TaskUploadFileType.Output, auth, ct).ConfigureAwait(false);
        using var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new MediaTypeHeaderValue(format switch
        { "wav" => "audio/wav", "png" => "image/png", _ => "application/json" });
        content.Headers.Add("x-ms-blob-type", "BlockBlob");
        var start = Stopwatch.GetTimestamp();
        using var reply = await _httpClient.PutAsync(upload.UploadUri, content, ct);
        reply.EnsureSuccessStatusCode();
        _transfers.Record(true, bytes.LongLength, Stopwatch.GetElapsedTime(start));
        return new PipelineOutput(tensorName, "Binary", FileUrl: upload.BlobUri, Format: format);
    }
}
