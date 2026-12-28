using InfiniteGPU.Backend.Features.Inference.Application;
using InfiniteGPU.Backend.Features.Inference.Domain;
using InfiniteGPU.Backend.Features.Pricing.Application;
using InfiniteGPU.Backend.Features.Pricing.Domain;
using InfiniteGPU.Backend.Features.Templates.Infrastructure;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    private sealed record BinaryReservation(long Ram, long Video, long StageRam, long StageVideo, string? Price);
    private static readonly Func<AppDbContext, Guid, CancellationToken, Task<BinaryReservation?>> ReadBinaryReservation =
        EF.CompileAsyncQuery((AppDbContext db, Guid id, CancellationToken ct) =>
            db.Subtasks.AsNoTracking().Where(s => s.TaskId == id)
                .Select(s => new BinaryReservation(s.Task.RequiredRamBytes, s.Task.RequiredVideoMemoryBytes,
                    s.RequiredRamBytes, s.RequiredVideoMemoryBytes, s.Task.PricingJson)).SingleOrDefault());

    private async Task BinaryMemoryFloorAsync(AppDbContext db, InferenceOptions limits)
    {
        // Use measured sizes without allocating the graph or the 128 MiB tensor.
        const long graph = 32L << 20, binary = 128L << 20;
        var direct = OnnxWorkingSet.Estimate(graph, binary);
        var modelOnly = OnnxWorkingSet.Estimate(graph, 0).PeakBytes;
        Require(direct.PeakBytes == 960L << 20 &&
            OnnxWorkingSet.Estimate(long.MaxValue, binary).PeakBytes == long.MaxValue &&
            OnnxWorkingSet.Estimate(graph, long.MaxValue).PeakBytes == long.MaxValue);
        foreach (long requestedRam in new[] { modelOnly, 2 * GiB })
        {
            var id = Guid.NewGuid();
            var path = ArtifactReference.Create(id, Guid.NewGuid(), TaskUploadFileType.Input, "x", "npy");
            var definition = new TemplateDefinition("onnx", Model, [new("x", "binary", "npy")], [new("y", "json")],
                Partitioning: new() { Enabled = false }, Resources: new TaskResourceRequirementsDto
                {
                    RamBytes = requestedRam, DiskBytes = GiB
                });
            var request = InferenceRequest.Create(OnnxRuns.Describe(id, definition),
                [[new("x", InferencePayloadType.Binary, null, path)]], 65536, 1);
            var quote = new RateCard().Compute(1, modelOnly + binary, 0, false, false);
            var writer = new OnnxRuns(db, database.Clock, new RunContext { Quote = quote }, database.Options,
                Options.Create(limits));
            await writer.CreateAsync(Requester, "binary input", definition, request,
                new OnnxWorkingSet(modelOnly, binary), quote, _ct, id);
            db.ChangeTracker.Clear();
            database.Sql.Reset();
            var actual = Present(await ReadBinaryReservation(db, id, _ct));
            Require(database.Sql.Statements.Length == 1 && actual.Ram == Math.Max(direct.PeakBytes, requestedRam + binary) &&
                actual.Video == 0 && actual.StageRam == actual.Ram &&
                actual.StageVideo == actual.Video && actual.Price == quote.Freeze());
        }
        Console.WriteLine("PASS 128 MiB binary input, automatic placement, ONNX memory floors and unchanged quotes.");
    }
}
