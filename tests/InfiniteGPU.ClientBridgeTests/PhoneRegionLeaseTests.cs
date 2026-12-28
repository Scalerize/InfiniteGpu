using InfiniteGPU.Contracts.Models;
using InfiniteGPU.MobileProvider;

internal static partial class PhoneProviderTests
{
    private static async Task CheckReplacementSourcesAsync(Uri api)
    {
        var source = Guid.NewGuid();
        var fixture = new PhoneTestState(sourceSubtaskId: source);
        using var http = new HttpClient(new TestStore(fixture)) { BaseAddress = api };
        var execute = new PortableExecution(new MobileArtifacts(http, "test-token", fixture.Storage), new LocalKernel());
        var offer = Resources.Offer(Preferences);
        var lease = Lease(fixture);
        var job = lease.Subtask;
        var grant = job.ExecutionSpec;
        var manifest = grant.RegionReuse;
        Check(job.Id != source && manifest.SourceSubtaskId == source);

        Task<SubmitResultDto> Run(RegionAssignment assignment) =>
            execute.ExecuteAsync(lease with { Subtask = assignment }, "owner", offer, default);
        Task<SubmitResultDto> With(RegionReuseDto metadata) =>
            Run(job with { ExecutionSpec = grant with { RegionReuse = metadata } });
        foreach (var invalid in new[]
        {
            manifest with { Scope = Guid.Empty },
            manifest with { SourceSubtaskId = Guid.Empty },
            manifest with { SourceSubtaskId = job.Id },
            manifest with { SourceSubtaskId = Guid.NewGuid() },
            manifest with { Sources = manifest.Sources with { Inputs = [] } },
            manifest with { ExpiresAtUtc = DateTimeOffset.UtcNow.AddSeconds(-1) },
            manifest with { ExpiresAtUtc = DateTimeOffset.UtcNow.AddMinutes(11) },
            manifest with { PreviousOutputs = new(job.TaskId, [new(0, "t2")]) },
            manifest with { PreviousOutputs = new(Guid.NewGuid(), [new(2, "t2")]) }
        }) await Reject<InvalidDataException>(() => With(invalid));
        await Reject<InvalidDataException>(() => With(null!));
        await Reject<InvalidDataException>(() => Run(job with { TaskId = Guid.NewGuid() }));
        await Reject<InvalidDataException>(() => Run(job with { AssignedProviderId = null }));
        await Reject<InvalidDataException>(() => Run(job with { ExecutionSpec = grant with { RegionPhase = "backward" } }));
        await Reject<InvalidDataException>(() => Run(job with
        {
            ParametersJson = job.ParametersJson.Replace(source.ToString(), job.Id.ToString(), StringComparison.Ordinal)
        }));
        Check(fixture.Downloads == 0 && fixture.Uploads == 0);

        await Reject<InvalidDataException>(() => With(manifest with { Scope = Guid.NewGuid() }));
        await Reject<InvalidDataException>(() => With(manifest with { GraphBytes = manifest.GraphBytes + 1 }));
        await Reject<InvalidDataException>(() => With(manifest with { InputBytes = manifest.InputBytes - 1 }));
        Check(fixture.Downloads == 3 && fixture.Uploads == 0);
        var input = fixture.Files[ArtifactReference.Create(job.TaskId, source, TaskUploadFileType.Input, "t0", "npy")];
        input[^1] ^= 1; // Change a value while leaving the NPY header and byte length valid.
        await Reject<InvalidDataException>(() => With(manifest));
        input[^1] ^= 1;
        Check(fixture.Downloads == 5 && fixture.Uploads == 0);

        string old = ArtifactReference.Create(job.TaskId, source, TaskUploadFileType.Output, "t2", "npy");
        using var crossed = new HttpClient(new TestStore(fixture, receipt: old)) { BaseAddress = api };
        var store = new MobileArtifacts(crossed, "test-token", fixture.Storage);
        await Reject<InvalidDataException>(() => store.UploadAsync(lease, "t2", fixture.Expected, default));
        Check(fixture.Uploads == 0);

        var result = await With(manifest);
        Check(result.SubtaskId == job.Id && result.LeaseId == lease.LeaseId &&
            fixture.Downloads == 8 && fixture.Uploads == 1 && fixture.Expected.AsSpan().SequenceEqual(fixture.Uploaded));
        Console.WriteLine("PASS Android replacement lease reads original scoped graph and tensors, rejects crossed IDs, altered content and stale deadlines, writes current output.");
    }
}
