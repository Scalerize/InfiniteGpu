using System.Text.Json;
using Azure.Storage.Blobs;
using InfiniteGPU.Backend.Features.Artifacts.Infrastructure;
using InfiniteGPU.Backend.Features.Templates.Application;
using InfiniteGPU.Backend.Features.Templates.Infrastructure;
using InfiniteGPU.Backend.Shared.Options;
using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Transport;
using InfiniteGPU.Contracts.Models;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Options;

namespace InfiniteGPU.DispatchTests;

internal static class MediaEnvelopeChecks
{
    internal static void Run()
    {
        AudioScheduleChecks.Verify();
        EncoderWindowChecks.Verify();
        TextScheduleChecks.Verify();
        // Signing is local to the Azure SDK. No live container or network access is required.
        var app = WebApplication.CreateEmptyBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        using var storage = new TaskArtifactStorage(new BlobServiceClient("UseDevelopmentStorage=true"),
            Options.Create(new AzureStorageOptions()), app.Environment);
        var links = new ActivationLinkBudget(storage);
        var files = new MediaFile[12];
        int longest = 0;
        for (int i = 0; i < files.Length; i++)
        {
            var key = new ArtifactAddress(Guid.NewGuid(), Guid.NewGuid(), TaskUploadFileType.Output, "activation", "igpa");
            var url = storage.Read(key, "owner-" + i, Guid.NewGuid());
            int actual = JsonEncodedText.Encode(url.AbsoluteUri).EncodedUtf8Bytes.Length;
            if (actual > links.MaximumJsonBytes || ActivationLinkBudget.MaximumBytes(url) != links.MaximumJsonBytes)
                throw new InvalidDataException("A signed activation URL exceeded the reservation.");
            longest = Math.Max(longest, actual);
            files[i] = new(url.AbsoluteUri, 900, new string('A', 64));
        }
        var markers = new MediaMarkers(true, "<vision>&", "終🌍");
        var layout = new MediaLayout(MediaKind.Video, 1, 16, 512, null, null, 2, null, 1, 0, markers);
        const string question = "Une \"question\"\nà <risque> 🌍?";
        var audio = layout with { Kind = MediaKind.Audio, AudioToken = 3 };
        var directed = audio with { RequiresPrompt = true };
        var speech = MediaPrompt.Create(directed, question, [files[0]]);
        var received = new Message(MessageKind.Media, ControlPayload.Encode(speech)).Read<MediaPrompt>(MessageKind.Media);
        if (MediaPrompt.Create(audio, null, []).Text != "Transcribe the audio." ||
            received.Text != question || !received.Layout.RequiresPrompt ||
            !ControlPayload.FitsText(question, ControlPayload.MediaTextCapacity(directed, 1, 900, links.MaximumJsonBytes)))
            throw new InvalidDataException("A prompted audio input lost its task or question.");
        foreach (var missing in new string?[] { null, "", "  " })
        {
            try { MediaPrompt.Create(received.Layout, missing, []); }
            catch (InvalidDataException) { continue; }
            throw new InvalidDataException("Missing question silently became transcription.");
        }
        var media = MediaPrompt.Create(layout, question, files);
        var payload = ControlPayload.Encode(media);
        bool Fits(string value, int parts, int urlLength) => ControlPayload.FitsText(value,
            ControlPayload.MediaTextCapacity(layout, parts, 900, urlLength));
        if (!Fits(question, files.Length, links.MaximumJsonBytes) ||
            new Message(MessageKind.Media, payload).Read<MediaPrompt>(MessageKind.Media).Text != question)
            throw new InvalidDataException("Unable to transmit the escaped prompt.");

        const string urlValue = "https://example.test/a?b=1&c=2";
        int urlBytes = JsonEncodedText.Encode(urlValue).EncodedUtf8Bytes.Length;
        var file = new MediaFile(urlValue, 900, new string('A', 64));
        var one = media with { Files = [file] };
        int free = ClusterProtocol.ControlBytes - ControlPayload.Encode(one).Length;
        var edge = one with { Text = question + new string('x', free) };
        if (ControlPayload.Encode(edge).Length != ClusterProtocol.ControlBytes ||
            !Fits(edge.Text, 1, urlBytes) || Fits(edge.Text + "x", 1, urlBytes) ||
            Fits(edge.Text, 2, urlBytes) || Fits(edge.Text, 1, urlBytes + 1) ||
            Fits(new string('&', free / 2), 1, urlBytes))
            throw new InvalidDataException("Control size does not match the escaped wire payload.");
        var image = layout with
        {
            Kind = MediaKind.Image, Tiling = new(16, 16, 256, 64, 1, 4, 0, true, true),
            Markers = markers with { ImageThumbnail = new string('x', 64) }
        };
        int ordinary = MediaPlanning.PromptBytes(layout, 12);
        if (ordinary != 12 + "<vision>&"u8.Length + "終🌍"u8.Length - 2 ||
            MediaPlanning.PromptBytes(image, 12) != ordinary + 64 - "<|img_thumbnail|>".Length ||
            MediaPlanning.PromptBytes(image with { Tiling = image.Tiling with { SpecialTokens = false } }, 12) != 12)
            throw new InvalidDataException("The tile marker reservation changed.");
        try { _ = ControlPayload.Encode(edge with { Text = edge.Text + "&" }); }
        catch (InvalidDataException)
        {
            Console.WriteLine($"PASS exact control boundary, {files.Length} activation URLs, {longest}/{links.MaximumJsonBytes} B.");
            return;
        }
        throw new InvalidOperationException("Accepted an oversized signed message.");
    }
}
