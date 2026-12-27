using InfiniteGPU.Compute.Hub;
using static TorchSharp.torch;

internal static partial class DenoisingChecks
{
    private static (Dictionary<string, string> Pins, RepositoryFixture.Snapshot[] Sources) AudioVideoSources(string reference)
    {
        const string visual = "local/visual", audio = "local/audio";
        const string a = "3af9ddb77eda02834413693b40587967a5e1f764";
        const string b = "289f09e05bad7b1e0f304c58da772323d4547e13";
        var pins = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [visual + "/vae"] = visual + "@" + a,
            [audio + "/audio_vae"] = audio + "@" + b
        };
        return (pins, [new(visual, a, Path.Combine(reference, "visual")), new(audio, b, Path.Combine(reference, "audio"))]);
    }

    private static async Task AudioVideoAsync(string reference, CancellationToken ct)
    {
        long count = Tensor.TotalCount;
        var root = Directory.CreateTempSubdirectory("InfiniteGPU-AudioVideo-");
        try
        {
            var (pins, sources) = AudioVideoSources(reference);
            using var hub = new HubClient(new RepositoryFixture(
                new(RepositoryFixture.Repository, RepositoryFixture.Revision, Path.Combine(reference, "model")), sources));
            var catalog = (await hub.InspectAsync(RepositoryFixture.Repository, RepositoryFixture.Revision, ct,
                new(PinnedComponents: pins))).ForCatalog();
            if (!catalog.RequiresComponentRuntime || catalog.Architecture != DiffusionArchitecture.Sana ||
                catalog.Network?.Denoising is not { TextLayers: 6, Layers: 12, Blocks: 9, AudioVideo.Transformer.AudioChannels: 4 } ||
                catalog.Supports("image-to-video") || !catalog.Supports("text-to-video") ||
                catalog.ComponentPins.Count != 2 || catalog.ComponentPins.Any(p => !pins.Contains(p)))
                throw new InvalidDataException("Invalid audio and visual component selection.");
            var policy = new HubReadPolicy(PinnedComponents: catalog.ComponentPins).ForWorker(catalog.CheckpointHeaders());
            var worker = await hub.InspectAsync(catalog.Repository, catalog.Revision, ct, policy);
            await CheckNativeStagesAsync(hub, catalog, worker, policy, reference,
                root.CreateSubdirectory("sana"), false, ct);
            if (Tensor.TotalCount != count) throw new InvalidDataException("Audiovisual diffusion leaked a tensor.");
        }
        finally { root.Delete(true); }
    }
}
