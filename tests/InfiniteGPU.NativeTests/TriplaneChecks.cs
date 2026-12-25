using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Contracts.Models;
using static TorchSharp.torch;

internal static partial class TriplaneChecks
{
    internal static async Task TestAsync(CancellationToken ct)
    {
        set_num_threads(1);
        long baseline = Tensor.TotalCount;
        var work = Directory.CreateTempSubdirectory("InfiniteGPU-PlaneTest-");
        try
        {
            ValidateSurface(ct);
            var fixture = TriplaneFixture.Create(work);
            using var hub = new HubClient(new RepositoryFixture(fixture.Main, fixture.Components));
            var bundle = await hub.InspectAsync(fixture.Model, fixture.Main.Revision, ct, fixture.Policy);
            var model = bundle.Network!.Triplane ?? throw new InvalidDataException("Missing learned plane configuration.");
            if (!bundle.Supports("image-to-3d") || model.ImageSize != 6 || model.Blocks != 8 || model.MeshSide(0) != 15 ||
                model.MeshSide(31) != 31) throw new InvalidDataException("Incorrect grid configuration.");
            var lower = model.Workspace(1, 64, 500);
            var upper = model.Workspace(64, 64, 500);
            if (lower.Where((n, i) => n > upper[i]).Any()) throw new InvalidDataException("Non-monotone field budget.");
            string image = Path.Combine(work.FullName, "input.image");
            string full = work.CreateSubdirectory("full").FullName;
            string reference = await RunStagesAsync(bundle, fixture.Policy, hub,
                fixture.Limits with { PrefillChunkTokens = 64 }, [new(0, model.Blocks, 0, 0)], image, full, false, ct);
            VerifyField(Path.Combine(full, "weights-stage-0"), model, ct);
            var steps = Enumerable.Range(0, model.Blocks).Select(i => new PipelineStage(i, 1, 0, 0)).ToArray();
            string actual = await RunStagesAsync(bundle, fixture.Policy, hub, fixture.Limits, steps, image,
                work.CreateSubdirectory("sliced").FullName, false, ct);
            CompareSurfaces(reference, actual);
            await FailureCasesAsync(fixture, bundle, ct);
        }
        finally { work.Delete(true); }
        if (Tensor.TotalCount != baseline) throw new InvalidDataException("The plane worker retained tensors.");
    }

    private static void CompareSurfaces(string expected, string actual)
    {
        byte[] left = File.ReadAllBytes(expected), right = File.ReadAllBytes(actual);
        int start = left.AsSpan().IndexOf("end_header\n"u8) + "end_header\n"u8.Length;
        if (left.Length != right.Length || !left.AsSpan(0, start).SequenceEqual(right.AsSpan(0, start)))
            throw new InvalidDataException("Surface dimensions changed across a stage boundary.");
        string header = Encoding.ASCII.GetString(left, 0, start);
        int count = int.Parse(header.Split('\n').Single(s => s.StartsWith("element vertex ", StringComparison.Ordinal))
            .Split(' ')[^1], System.Globalization.CultureInfo.InvariantCulture);
        float error = 0;
        int offset = start;
        for (int i = 0; i < count; ++i, offset += 15)
        {
            var a = MemoryMarshal.Cast<byte, float>(left.AsSpan(offset, 12));
            var b = MemoryMarshal.Cast<byte, float>(right.AsSpan(offset, 12));
            for (int j = 0; j < 3; j++) error = Math.Max(error, Math.Abs(a[j] - b[j]));
            if (!left.AsSpan(offset + 12, 3).SequenceEqual(right.AsSpan(offset + 12, 3)))
                throw new InvalidDataException("Vertex colours changed after partitioning.");
        }
        if (error > 2e-5 || !left.AsSpan(offset).SequenceEqual(right.AsSpan(offset)))
            throw new InvalidDataException("Mesh connectivity or positions changed after partitioning.");
        Console.WriteLine($"PASS all stage cuts, same connectivity and colours, maximum position error {error:G4}.");
    }

    private static async Task FailureCasesAsync(SpatialRepositoryFixture fixture, PipelineBundle bundle, CancellationToken ct)
    {
        foreach (var yaml in new[] { "a: 1\na: 2", "a: !!binary nope", "a: &anchor", "a: *other", "x: {a: 3}",
            "x: y\n   z: 1", "x:\n  a: 2\n   b: 3", "x:\n\tb: 1", "a: ${other.key}", "a: ../../file", "x: |\n  z" })
            await Reject(() => Task.FromResult(ScalarYaml.Read(Encoding.UTF8.GetBytes(yaml), ct)));
        await Reject(() => Task.FromResult(ScalarYaml.Read([0xff, 0xfe, 0x0d], ct)));
        using var hub = new HubClient(new RepositoryFixture(fixture.Main, fixture.Components));
        await Reject(() => hub.InspectAsync(fixture.Model, fixture.Main.Revision, ct, new HubReadPolicy()));
        var pin = fixture.Components.Single();
        await Reject(() => hub.InspectAsync(fixture.Model, fixture.Main.Revision, ct,
            fixture.Policy with { PinnedComponents = new Dictionary<string, string>
                { [pin.Repository] = $"other/repo@{pin.Revision}/config.json" } }));
        if (ComponentSource.Valid($"{pin.Repository}@{pin.Revision}/other/config.json") ||
            ComponentSource.Valid($"{pin.Repository}@{pin.Revision}/config.py"))
            throw new InvalidDataException("Unexpected encoder source was accepted.");

        using var json = JsonDocument.Parse(bundle.Files.Single(f => f.Name == "config.json").Content!);
        var weights = bundle.Index!;
        foreach (string key in new[] { TriplaneConfiguration.Queries, "backbone.transformer_blocks.0.attn1.to_q.weight",
                     "image_tokenizer.model.layernorm.bias", "decoder.layers.4.bias", "post_processor.upsample.weight" })
            await Reject(() => Task.FromResult(TensorSchema.Bind(json.RootElement, weights.Select(t => t.Name == key
                ? t with { Dimensions = [99] } : t).ToArray())));
        await Reject(() => Task.FromResult(bundle.Network!.Triplane!.MeshSide(int.MaxValue)));
        Console.WriteLine("PASS malformed YAML, missing or mismatched pins, incompatible weights and oversized resolution rejected.");
    }

    private static async Task Reject(Func<Task> action)
    {
        try { await action(); }
        catch (Exception ex) when (ex is NotSupportedException or InvalidDataException) { return; }
        throw new InvalidDataException("Invalid plane metadata was accepted.");
    }
}
