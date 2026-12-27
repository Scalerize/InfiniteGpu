using Azure.Core.Pipeline;
using Azure.Storage.Blobs;
using InfiniteGPU.Backend.Features.Artifacts.Infrastructure;
using InfiniteGPU.Backend.Shared.Options;
using Microsoft.AspNetCore.Builder;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    // Sign locally. Do not send even container initialization to a live storage endpoint.
    private sealed class ContainerProbe : HttpMessageHandler
    {
        internal int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Require(request.Method == HttpMethod.Put && request.RequestUri?.IsLoopback == true);
            Calls++;
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.Created)
            {
                RequestMessage = request
            });
        }
    }

    private async Task CheckCpuArtifactAccessAsync(AppDbContext db, Subtask work, bool allowed)
    {
        Require(ArtifactReference.TryParse(work.OnnxModelBlobUri!, out var key));
        var probe = new ContainerProbe();
        using var transport = new HttpClientTransport(probe);
        var local = new BlobServiceClient("UseDevelopmentStorage=true", new BlobClientOptions { Transport = transport });
        var host = WebApplication.CreateEmptyBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        using var storage = new TaskArtifactStorage(local, Options.Create(new AzureStorageOptions()), host.Environment);
        var urls = new TaskUploadUrlService(storage, db, database.Clock);
        Task<Uri> Read(string user) => urls.GenerateReadUrlAsync(user, key.TaskId, key.SubtaskId, key.FileType,
            key.InputName, key.FileExtension, _ct);
        Task<TaskUploadUrlResult> Produce() => urls.GenerateUploadUrlAsync(Other, work.TaskId, work.Id,
            TaskUploadFileType.Output, "result", "igt", _ct);
        int Reads() => database.Sql.Statements.Count(sql => sql.StartsWith("SELECT", StringComparison.Ordinal));

        string? path = null;
        if (key.TaskId == work.TaskId)
        {
            database.Sql.Reset();
            path = (await Read(Requester)).AbsolutePath;
            Require(Reads() == 1);
        }
        database.Sql.Reset();
        if (allowed)
        {
            var uri = await Read(Other);
            Require(uri.IsLoopback && (path == null || uri.AbsolutePath == path));
        }
        else await ThrowsAsync<UnauthorizedAccessException>(() => Read(Other));
        Require(Reads() == (key.TaskId == work.TaskId ? 1 : 2));
        database.Sql.Reset();
        if (allowed) Require((await Produce()).UploadUri.Length != 0);
        else await ThrowsAsync<UnauthorizedAccessException>(() => Produce());
        Require(Reads() == 1 && probe.Calls == (allowed ? 1 : 0));
    }
}
