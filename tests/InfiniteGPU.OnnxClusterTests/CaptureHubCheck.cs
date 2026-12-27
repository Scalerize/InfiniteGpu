using System.Diagnostics;
using System.Text.Json;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Desktop.Services;
using InfiniteGPU.Desktop.Services.Partitioning;

namespace InfiniteGPU.OnnxClusterTests;

/// <summary>Exercise the shipping AppContainer and the same model admission as the
/// desktop. The test transport rejects any request for actual parameter bytes.</summary>
internal static class CaptureHubCheck
{
    internal static async Task<int> RunAsync(string selector, string directory, string[] options)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        bool replay = options.Contains("--offline");
        string[] task = options.Where(option => option != "--offline").ToArray();
        bool generate = task is ["--image-text" or "--audio-text", _];
        if (task.Length > 2 || !HubLocation.Valid(selector) ||
            !generate && task.Any(t => t.StartsWith("--", StringComparison.Ordinal)))
            throw new ArgumentException("Expected owner/model[/folder] output [--offline] [task [class] | --image-text file | --audio-text file]");
        var location = HubLocation.Parse(selector);
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(8));
        var ct = limit.Token;
        Directory.CreateDirectory(directory);
        using var audit = new HubSurvey.Audit(Path.Combine(directory, "metadata"), replay,
            location.Repository, headersOnly: true);
        using var hub = new HubClient(audit);
        var pin = await hub.PinComponentAsync(location.Repository, ct, new() { IncludeAlternatives = true });
        var request = new GraphImport(Guid.NewGuid(), selector, pin[^40..], null, 128, true, 512, true,
            LibraryTask: generate ? null : task.ElementAtOrDefault(0), ClassName: generate ? null : task.ElementAtOrDefault(1));
        if (generate)
        {
            if (new FileInfo(task[1]).Length is < 1 or > LibraryMedia.MaxInput)
                throw new InvalidDataException("A small test image or WAV file is required.");
            string kind = task[0] == "--image-text" ? "image" : "audio";
            request = request with { SelectedMedia = new LibraryMedia(kind, await File.ReadAllBytesAsync(task[1], ct)),
                MediaGeneration = new(7) };
        }
        var work = Directory.CreateTempSubdirectory("InfiniteGPU-Inspection-");
        try
        {
            const long maximum = 512L << 30;
            const long graphLimit = 128L << 20;
            var path = Path.Combine(work.FullName, "model.onnx");
            string owner = Guid.NewGuid().ToString("N");
            var timer = Stopwatch.StartNew();
            var capture = await BackgroundWorkService.CaptureGraphAsync(hub, request, path, graphLimit,
                maximum, owner, ct);
            var graph = capture.Graph;
            long cold = timer.ElapsedMilliseconds;
            var parser = new OnnxParsingService();
            var signature = parser.GetInputOutputNames(path, ct);
            if (signature.Inputs.Count == 0 || signature.Outputs.Count == 0)
                throw new InvalidDataException("A typed signature is required.");
            await using var stream = File.OpenRead(path);
            var package = await PinnedOnnxPackage.InspectAsync(hub, graph, stream, graphLimit, maximum, ct);
            if (package is not { Captured: true, WeightBytes: > 0 } || package.Digest != graph.Digest ||
                package.Revision != audit.Revision || package.Repository != location.Repository)
                throw new InvalidDataException("Invalid checkpoint references.");
            if (generate)
            {
                if (capture.Media?.Decoder is not { MaxNewTokens: 7 } decoder || capture.Processor != null ||
                    capture.Media.Tensors.Count != signature.Inputs.Count || signature.Outputs.Count != 2)
                    throw new InvalidDataException("The selected media processor or token decoder is missing.");
                var reference = new PinnedTokenDecoder(graph.Repository, graph.Revision, graph.File, graph.Digest!, decoder);
                _ = await hub.GetTextDecoderAsync(reference, ct);
            }
            timer.Restart();
            var cached = await BackgroundWorkService.CaptureGraphAsync(hub, request,
                Path.Combine(work.FullName, "cached.onnx"), graphLimit, maximum, owner, ct);
            if (cached.Graph.Digest != graph.Digest || cached.Media?.Decoder != capture.Media?.Decoder ||
                generate && capture.Media!.Tensors.Any(item => !item.Value.AsSpan().SequenceEqual(cached.Media!.Tensors[item.Key])))
                throw new InvalidDataException("The capture changed during replay.");
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                selector, package.Revision, package.GraphBytes, package.WeightBytes, package.Digest, signature,
                processor = capture.Media?.ClassName, decoder = capture.Media?.Decoder?.ClassName,
                metadata = audit.Bytes, audit.Requests, coldMs = cold, warmMs = timer.ElapsedMilliseconds
            }));
            return 0;
        }
        catch (CaptureSelectionException selection)
        {
            Console.WriteLine(JsonSerializer.Serialize(selection.Choices));
            return 2;
        }
        finally { work.Delete(true); }
    }
}
