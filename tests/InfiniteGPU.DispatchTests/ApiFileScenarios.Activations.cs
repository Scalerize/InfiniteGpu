#if DISPATCH_REAL_PIPELINES
using System.Collections.Concurrent;
using System.Text.Json;
using InfiniteGPU.Desktop.Services;
using Microsoft.AspNetCore.SignalR.Client;
using TypedSignalR.Client;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    private sealed partial class FileScenarios
    {
        private readonly ConcurrentDictionary<Guid, Task<Dictionary<Guid, byte[]>>> _incoming = new();
        private int _directTransfers, _activationUploads;
        internal bool DeclineLink { get; set; }
        internal bool HasSpare { get; init; }

        private ActivationClient Peer(ITaskHub hub, bool receiver) =>
            new(hub, http.BaseAddress!, () => !receiver || !DeclineLink, [],
                TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(1));

        private async Task<Dictionary<Guid, byte[]>> ReceiveActivationAsync(ExecutionRequestedDto work, HubConnection connection)
        {
            var job = Present(JsonSerializer.Deserialize<PipelineParameters>(work.Subtask.ParametersJson, JsonSerializerOptions.Web));
            var part = Present(job.Partition);
            PipelineActivation[] inputs = part.Join ?? [Present(part.Input)];
            var client = Peer(connection.CreateHubProxy<ITaskHub>(ct), true);
            var folder = Directory.CreateTempSubdirectory("InfiniteGPU.Test.Inputs.");
            string PathFor(int index) => Path.Combine(folder.FullName, $"input.{index}");
            try
            {
                var received = await client.ReceiveInputsAsync(work, inputs, PathFor, ct);
                var result = new Dictionary<Guid, byte[]>();
                foreach (var link in Present(work.ActivationLinks))
                {
                    if (!received[link.InputIndex]) continue;
                    Interlocked.Increment(ref _directTransfers);
                    result.Add(link.SourceId, await File.ReadAllBytesAsync(PathFor(link.InputIndex), ct));
                }
                return result;
            }
            finally { folder.Delete(recursive: true); }
        }

        private async Task TransferActivationsAsync(Assignment assignment, OfflineResult response)
        {
            var work = assignment.Work;
            var hub = assignment.Connection.CreateHubProxy<ITaskHub>(ct);
            var client = Peer(hub, false);
            var parts = response.Windows ?? [Present(response.Binary)];
            var folder = Directory.CreateTempSubdirectory("InfiniteGPU.Test.Activations.");
            try
            {
                var files = new ActivationFile[parts.Length];
                var outputs = new OfflineOutput[parts.Length];
                for (int i = 0; i < parts.Length; ++i)
                {
                    var path = Path.Combine(folder.FullName, $"result.{i}.bin");
                    await File.WriteAllBytesAsync(path, parts[i], ct);
                    var name = PipelinePartition.OutputName(i, parts.Length);
                    var hash = Digest(parts[i]);
                    files[i] = new(path, parts[i].LongLength, hash);
                    outputs[i] = new(name, "Binary", FileUrl: ArtifactReference.Create(work.Subtask.TaskId, work.Subtask.Id,
                        TaskUploadFileType.Output, name, "igpa"), Format: "igpa", Sha256: hash, Bytes: parts[i].LongLength);
                }

                var report = new SubmitResultDto
                {
                    SubtaskId = work.Subtask.Id, LeaseId = work.LeaseId, CompletedAtUtc = DateTimeOffset.UtcNow,
                    Metrics = response.Metrics, Outputs = outputs
                };
                if (!await client.SendAsync(report, files, async (i, _) =>
                {
                    var address = new ArtifactAddress(work.Subtask.TaskId, work.Subtask.Id, TaskUploadFileType.Output,
                        outputs[i].TensorName, "igpa");
                    Require(await UploadAsync(assignment.Identity, address, parts[i]) == outputs[i].FileUrl);
                    Interlocked.Increment(ref _activationUploads);
                }, ct)) await hub.SubmitResult(report);
            }
            finally { folder.Delete(recursive: true); }
        }
    }
}
#endif
