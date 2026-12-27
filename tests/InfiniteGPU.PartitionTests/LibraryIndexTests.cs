using System.Text;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Desktop.Services.Partitioning;
using Xunit;

namespace InfiniteGPU.PartitionTests;

public sealed class LibraryIndexTests
{
    [Theory]
    [InlineData(LibraryIndex.Modular)]
    [InlineData(LibraryIndex.Standard)]
    public async Task DiscoverAndPinOnlyComponentsWithLocalData(string index)
    {
        var root = Directory.CreateTempSubdirectory("InfiniteGPU-Index-");
        try
        {
            const string description = """
                {
                  "_class_name":"ExamplePipeline",
                  "_blocks_class_name":"ExampleBlocks",
                  "encoder":["transformers","NewEncoder"],
                  "net":["diffusers","NewDecoder",{"repo":null,"subfolder":"net","type_hint":["diffusers","NewDecoder"]}],
                  "unrelated":["diffusers","OtherDecoder",{"subfolder":"net"}],
                  "empty":["transformers","Empty"],
                  "remote":["untrusted","Net"],
                  "clock":[null,null]
                }
                """;
            await File.WriteAllTextAsync(Path.Combine(root.FullName, index), description);
            foreach (string role in new[] { "net", "encoder", "unrelated", "remote" })
                await WriteCheckpointAsync(root.CreateSubdirectory(role), "net.safetensors");
            using var hub = new HubClient(new RepositoryFixture(root.FullName));
            var failure = await InspectUnknownAsync(hub);
            var alternatives = Assert.IsType<ModelAlternatives>(failure.Alternatives);
            Assert.Equal(["encoder", "net"], alternatives.LibraryComponents!.Select(c => c.Name));
            var snapshot = await hub.SnapshotAsync(RepositoryFixture.Repository + "/net",
                RepositoryFixture.Revision, 1024, default, includeLibraryIndex: true);
            Assert.Equal("net", snapshot.Component!.Name);
            Assert.Equal("net/", snapshot.Location.Folder);
            var output = root.CreateSubdirectory("review");
            snapshot.WriteLibraryFiles(output.FullName);
            Assert.Equal(description, await File.ReadAllTextAsync(Path.Combine(output.FullName, index)));
            Assert.Equal(2, output.EnumerateFiles("*", SearchOption.AllDirectories).Count());
            Assert.Throws<InvalidDataException>(() => (snapshot with { Component = snapshot.Component with { Name = "../other" } })
                .WriteLibraryFiles(output.FullName));
            var changed = new Dictionary<string, byte[]>(snapshot.MetadataFiles!)
            {
                [index] = Encoding.UTF8.GetBytes(description.Replace("NewDecoder", "OtherDecoder"))
            };
            var stale = snapshot with { MetadataFiles = changed };
            Assert.NotEqual(snapshot.Fingerprint(), stale.Fingerprint());
            Assert.Throws<InvalidDataException>(() => stale.WriteLibraryFiles(output.FullName));
            await Assert.ThrowsAsync<NotSupportedException>(() => hub.SnapshotAsync(RepositoryFixture.Repository + "/remote",
                RepositoryFixture.Revision, 1024, default, includeLibraryIndex: true));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task WholeCheckpointsCanBeSelectedByNameWithoutGuessingAcrossVariants()
    {
        var root = Directory.CreateTempSubdirectory("InfiniteGPU-Variants-");
        try
        {
            const string single = "some.version.safetensors";
            var folder = root.CreateSubdirectory("ten");
            await WriteCheckpointAsync(folder, single);
            await WriteCheckpointAsync(folder, "other.safetensors");
            await WriteCheckpointAsync(folder, "ignored-00001-of-00002.safetensors");
            using var hub = new HubClient(new RepositoryFixture(root.FullName));
            const string id = RepositoryFixture.Repository + "/ten";
            var failure = await InspectUnknownAsync(hub, id);
            Assert.Equal(ModelLoadFailure.SelectVariant, failure.Failure);
            var options = Assert.IsType<ModelAlternatives>(failure.Alternatives);
            Assert.Equal([id + "/other.safetensors", id + "/" + single], options.Variants);
            Assert.False(options.CanCapture);
            Assert.Equal(["other.safetensors", single], options.ProgramFiles!);
            var selected = await InspectUnknownAsync(hub, id + "/" + single);
            Assert.True(selected.Alternatives!.CanCapture);
            Assert.Equal([single], selected.Alternatives.ProgramFiles!);
            Assert.Empty(selected.Alternatives.Variants);
            var source = await hub.SnapshotAsync(id + "/" + single, RepositoryFixture.Revision, 1024, default);
            Assert.Equal(single, Assert.Single(source.Shards).Remote);
            Assert.Equal("ten/", source.Location.Folder);
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                hub.SnapshotAsync(id + "/missing.safetensors", RepositoryFixture.Revision, 1024, default));
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                hub.SnapshotForModuleAsync(id, RepositoryFixture.Revision, "../other.safetensors",
                    "model"u8.ToArray(), 1024, default));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void PinsAreOrderIndependentAndSeparateHeaderIdentitiesAcrossRevisions()
    {
        const string model = RepositoryFixture.Repository;
        const string revision = RepositoryFixture.Revision;
        const string first = "lab/model";
        const string second = "lab/text/layer";
        var a = new Dictionary<string, string> { [first] = first + "@" + revision, [second] = "lab/text@" + revision };
        var b = a.Reverse().ToDictionary();
        Assert.Equal(ComponentSelection.Uri(model, revision, a), ComponentSelection.Uri(model, revision, b));
        b[first] = first + "@" + new string('b', 40);
        Assert.NotEqual(ComponentSelection.Uri(model, revision, a), ComponentSelection.Uri(model, revision, b));
        var configured = new HubReadPolicy { PinnedComponents = a };
        Assert.Throws<ArgumentException>(() => ComponentSelection.Apply(configured, b));
        Assert.Throws<ArgumentException>(() => ComponentSelection.Check(b, a));
        Assert.Throws<ArgumentException>(() => ComponentSelection.Key(new Dictionary<string, string> { [first] = a[second] }));
        Assert.Throws<ArgumentException>(() => ComponentSelection.Key(new Dictionary<string, string> { ["lab/model/../encoder"] = a[first] }));
        var chosen = new Dictionary<string, string> { [first] = "" };
        var applied = ComponentSelection.Apply(configured, chosen);
        Assert.Equal(a[first], applied.PinnedComponents![first]);
        Assert.Single(applied.SelectedComponents!);
        ComponentSelection.Check(chosen, a);
        Assert.Throws<ArgumentException>(() => ComponentSelection.Check(chosen, new Dictionary<string, string>()));
    }

    [Fact]
    public void RepeatedNamesInDifferentComponentsAreBoundToOneRoleAndFile()
    {
        var assets = new Dictionary<string, GraphWeightFile>(StringComparer.Ordinal);
        foreach (var role in new[] { "encoder", "decoder" })
        {
            string path = role + "/state.safetensors";
            var weights = new Dictionary<string, WeightSlice>(StringComparer.Ordinal)
            {
                ["layer.weight"] = new WeightSlice("layer.weight", path, 128, 8, "F32", [2])
            };
            assets.Add(path, new(path, path, 136, weights));
            var tensor = new OnnxExternalTensor($"infinitegpu.component.{role}.layer.weight", path,
                1, [2], 128, 8, 8);
            var header = new GraphAsset(136, weights);
            Assert.Equal(128, tensor.OffsetIn(header));
            Assert.Equal(128, tensor.Resolve(assets, weights).Start);
            Assert.Throws<InvalidDataException>(() => (tensor with { Offset = 129 }).OffsetIn(header));
            Assert.Throws<InvalidDataException>(() => (tensor with { Type = 11 }).OffsetIn(header));
            Assert.Throws<InvalidDataException>(() => (tensor with { Dimensions = [1, 2] }).OffsetIn(header));
            Assert.Throws<InvalidDataException>(() => (tensor with { Location = "another/state.safetensors" }).OffsetIn(header));
            weights.Add(tensor.Name, weights["layer.weight"]);
            Assert.Throws<InvalidDataException>(() => tensor.OffsetIn(header));
        }
    }

    [Fact]
    public void UnsafeIdentifiersAndUntrustedPipelinesCannotReachTheCaptureDirectory()
    {
        foreach (var name in new[] { "NUL", "a.b", "../a", "LPT1", "COM1", "con", "aux", "1a", "net/path", "_hidden" })
            Assert.False(LibraryIndex.SafeName(name));
        Assert.Throws<NotSupportedException>(() => LibraryIndex.Read(LibraryIndex.Standard,
            """{"_class_name":"Pipeline","auto_map":{},"net":["diffusers","Net"]}"""u8.ToArray()));
        Assert.Throws<NotSupportedException>(() => LibraryIndex.Read(LibraryIndex.Modular,
            """{"_class_name":"Pipeline","net":["diffusers","Net"]}"""u8.ToArray()));
        Assert.Throws<InvalidDataException>(() => LibraryIndex.Read(LibraryIndex.Standard,
            """{"_class_name":"Pipeline","net":["diffusers","Net"],"net":["diffusers","Other"]}"""u8.ToArray()));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"model_type\":null,\"architectures\":[\"LocalNet\"]}")]
    [InlineData("{\"d_model\":384,\"distr_output\":{\"_target_\":\"custom.Output\"}}")]
    [InlineData("{\"_class_name\":\" \"}")]
    public async Task UndeclaredProgramsOfferOnlyTheExplicitArchitecturePath(string description)
    {
        var root = Directory.CreateTempSubdirectory("InfiniteGPU-Declaration-");
        try
        {
            const string filename = "model.safetensors";
            await WriteCheckpointAsync(root, filename);
            await File.WriteAllTextAsync(Path.Combine(root.FullName, "config.json"), description);
            using var hub = new HubClient(new RepositoryFixture(root.FullName));
            foreach (string selector in new[] { RepositoryFixture.Repository, RepositoryFixture.Repository + "/" + filename })
            {
                var response = await InspectUnknownAsync(hub, selector);
                Assert.Equal(ModelLoadFailure.ProgramRequired, response.Failure);
                var choices = Assert.IsType<ModelAlternatives>(response.Alternatives);
                Assert.False(choices.CanCapture);
                Assert.Equal([filename], choices.ProgramFiles!);
                await Assert.ThrowsAsync<NotSupportedException>(() =>
                    hub.SnapshotAsync(selector, RepositoryFixture.Revision, 1024, default));
            }
        }
        finally { root.Delete(true); }
    }

    private static Task<ModelLoadException> InspectUnknownAsync(HubClient hub, string id = RepositoryFixture.Repository) =>
        Assert.ThrowsAsync<ModelLoadException>(() =>
            hub.InspectAsync(id, RepositoryFixture.Revision, default, new() { IncludeAlternatives = true }));

    private static async Task WriteCheckpointAsync(DirectoryInfo folder, string file)
    {
        await File.WriteAllTextAsync(Path.Combine(folder.FullName, "config.json"), """{"model_type":"unseen"}""");
        await using var target = File.Create(Path.Combine(folder.FullName, file));
        await target.WriteAsync(HubClient.CompactHeader([new WeightSlice("test", file, 0, 4, "F32", [1])]));
        await target.WriteAsync(BitConverter.GetBytes(0.125f));
    }
}
