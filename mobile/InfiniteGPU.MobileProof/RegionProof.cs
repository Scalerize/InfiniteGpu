using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Mobile.Diagnostics.Vulkan;
using InfiniteGPU.MobileProvider;
using InfiniteGPU.Runtime.Delegation;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.Mobile.Isolated;

/// <summary>Fixed, local-only lease. Its artifact client has no network transport or account credentials.</summary>
internal sealed record RegionProof(int GraphBytes, long WorkingBytes, int OutputBytes, string Sha256,
    string Device, double CpuMs, double TotalMs)
{
    internal static async Task<RegionProof> RunAsync(CancellationToken ct)
    {
        long start = Stopwatch.GetTimestamp();
        if (!await PhoneProvider.IsAvailableAsync(ct).ConfigureAwait(false))
            throw new NotSupportedException("CPU engine unavailable.");
        var task = Guid.NewGuid();
        var subtask = Guid.NewGuid();
        const string owner = "isolated";
        string File(TaskUploadFileType type, string name, string extension) =>
            ArtifactReference.Create(task, subtask, type, name, extension);

        var region = new Region([new(ScalarType.Float32, [1, 1, 3, 3]), new(ScalarType.Float32, [1, 1, 2, 2])],
            [new(new Convolution(2, 1, false, [], [], []), [0, 1])], [2], 4096);
        var graph = PortableRegionGraph.Compile(region, ct);
        string model = File(TaskUploadFileType.Model, "model", "onnx");
        string image = File(TaskUploadFileType.Input, "t0", "npy");
        string filter = File(TaskUploadFileType.Input, "t1", "npy");
        string output = File(TaskUploadFileType.Output, "t2", "npy");
        byte[] Npy(int slot, float[] values) =>
            [.. PortableRegionGraph.Header(region.Values[slot]), .. MemoryMarshal.AsBytes(values.AsSpan())];
        var pixels = Npy(0, ConvolutionSample.Input);
        var weights = Npy(1, ConvolutionSample.Filter);
        var scope = Guid.NewGuid();
        string Digest(byte[] bytes) => RegionSourceDigests.Compute(scope, bytes);
        var manifest = new RegionReuseDto(scope, DateTimeOffset.UtcNow.AddMinutes(2),
            new(Digest(graph), [Digest(pixels), Digest(weights)]), graph.Length, pixels.Length + weights.Length, subtask);
        var settings = new RegionSettings(new([new("t0", "Binary", image, null, null),
            new("t1", "Binary", filter, null, null)], [new("t2", "Binary", null, "npy", null)]));
        var assignment = new RegionAssignment(subtask, task, TaskType.Inference, owner,
            JsonSerializer.Serialize(settings, ProviderJson.Default.RegionSettings),
            new("inference", WorkerEngineProfileDto.PortableRegionProfile, model,
                Convert.ToHexString(SHA256.HashData(graph)), false, false, null, null, null, null, manifest),
            new(512 << 20, 0, 256 << 20, false, false));
        var grant = new RegionLease(Guid.NewGuid(), owner, true, assignment, 4096);
        var wire = JsonSerializer.SerializeToUtf8Bytes(grant, ProviderJson.Default.RegionLease);
        var lease = JsonSerializer.Deserialize(wire, ProviderJson.Default.RegionLease) ?? throw new InvalidDataException();
        var expected = Npy(2, ConvolutionSample.Expected);
        var store = new ProofArtifacts(lease, output, new()
        {
            [model] = graph, [image] = pixels, [filter] = weights
        });
        using var http = new HttpClient(store) { BaseAddress = new Uri("https://local.invalid") };
        var executor = new PortableExecution(new MobileArtifacts(http, owner, "results.invalid"), new LocalKernel());
        // These are limits on a single local operation. No offer or connection is registered.
        var limits = new HardwareCapabilitiesDto
        {
            CpuCoreCount = 1, AvailableRamBytes = 512 << 20, AvailableDiskBytes = 256 << 20,
            Engines = new(WorkerEngineProfileDto.Revision) { PortableRegions = true, AcceleratorsAllowed = false }
        };
        var result = await executor.ExecuteAsync(lease, owner, limits, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        string digest = Convert.ToHexStringLower(SHA256.HashData(expected));
        if (result.LeaseId != lease.LeaseId || result.SubtaskId != subtask || result.Metrics.Device != "cpu" ||
            result.Outputs is not OutputReceipt[] { Length: 1 } receipts ||
            receipts[0].FileUrl != output || receipts[0].Sha256 != digest ||
            !store.Written.AsSpan().SequenceEqual(expected)) throw new InvalidDataException();
        return new(graph.Length, result.Metrics.WorkingBytes, expected.Length, digest, result.Metrics.Device,
            1000 * result.Metrics.ComputeSeconds, Stopwatch.GetElapsedTime(start).TotalMilliseconds);
    }

    private sealed class ProofArtifacts(RegionLease lease, string output, Dictionary<string, byte[]> source) : HttpMessageHandler
    {
        internal byte[]? Written { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var uri = request.RequestUri ?? throw new InvalidDataException();
            var response = new HttpResponseMessage { RequestMessage = request };
            if (request.Method == HttpMethod.Get && uri.Host == "local.invalid" &&
                source.Remove(uri.PathAndQuery, out var data))
                response.Content = new ByteArrayContent(data);
            else if (request.Method == HttpMethod.Post && uri.AbsoluteUri == "https://local.invalid/api/tasks/upload-url")
            {
                var body = await request.Content!.ReadFromJsonAsync(ProviderJson.Default.UploadBody, ct).ConfigureAwait(false);
                if (body != new UploadBody(lease.Subtask.TaskId, lease.Subtask.Id, lease.LeaseId,
                    (int)TaskUploadFileType.Output, "t2", "npy")) throw new InvalidDataException();
                response.Content = JsonContent.Create(new UploadTicket(output, new("https://results.invalid/t2"),
                    DateTimeOffset.UtcNow.AddMinutes(2)), ProviderJson.Default.UploadTicket);
            }
            else if (request.Method == HttpMethod.Put && uri.AbsoluteUri == "https://results.invalid/t2" &&
                request.Headers.Authorization == null && source.Count == 0 && Written == null)
            {
                Written = await request.Content!.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
                response.StatusCode = HttpStatusCode.Created;
            }
            else throw new InvalidDataException();
            return response;
        }
    }
}
