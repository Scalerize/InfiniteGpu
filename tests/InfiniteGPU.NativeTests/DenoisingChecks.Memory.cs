using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Pipelines.Diffusion;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

internal static partial class DenoisingChecks
{
    private static void Profile(string root, string phase, CancellationToken ct)
    {
        if (phase is not ("decode" or "encode" or "both")) throw new ArgumentException("Expected decode, encode or both.");
        using var process = Process.GetCurrentProcess();
        long started = Stopwatch.GetTimestamp();
        void Measure(string name)
        {
            process.Refresh();
            Console.WriteLine($"{name} wall {Stopwatch.GetElapsedTime(started).TotalSeconds:F3}s, " +
                $"commit {process.PrivateMemorySize64 / (double)MiB:F1} MiB, peak {process.PeakPagedMemorySize64 / (double)MiB:F1} MiB.");
            started = Stopwatch.GetTimestamp();
        }
        var work = Directory.CreateTempSubdirectory("InfiniteGPU-Autoencoder-");
        try
        {
            var json = JsonSerializerOptions.Web;
            PipelineRequest Request(int i) => JsonSerializer.Deserialize<PipelineRequest>(File.ReadAllBytes(
                Path.Combine(root, $"stage-{i}-0", "request.json")), json) ?? throw new InvalidDataException("Missing request.");
            int index = Request(0).Parameters.Partition!.Stages.Length - 1;
            var request = Request(index);
            var limits = request.Parameters.Pipeline.Limits!;
            var size = new RenderSize(limits.DiffusionVideoWidth, limits.DiffusionVideoHeight, limits.DiffusionVideoFrames);
            string source = Path.Combine(root, $"stage-{index}-0");
            string model = Path.Combine(root, $"weights-stage-{index}");
            File.Copy(Path.Combine(source, "input.activation"), Path.Combine(work.FullName, "input.activation"));
            using var inference = inference_mode();
            using var scope = NewDisposeScope();
            using var weights = new ModelWeights(new SafeTensorArchive(model), ct,
                streamFromBytes: request.Parameters.Partition!.Stages[index].StreamFromBytes);
            var stage = new StageContext(work.FullName, model, weights, request.Parameters, limits, ct);
            var vae = new WanModel(stage, size);
            using var stream = new ActivationStream(stage, false);
            var latent = vae.Resume(stream, false)[0];
            stream.ExpectEnd();
            Measure("load");
            var pixels = phase == "encode" ? zeros([1, 3, size.Frames, size.Height, size.Width]) : vae.Decode(latent);
            Measure(phase == "encode" ? "blank" : "decode");
            if (phase == "decode") return;
            _ = RenderOutput.Write(stage, pixels, size, true);
            Measure("encode");
            if (phase == "both")
            {
                using var output = File.OpenRead(stage.OutputPath);
                if (!SHA256.HashData(output).AsSpan().SequenceEqual(File.ReadAllBytes(Path.Combine(source, "expected.mp4.sha256"))))
                    throw new InvalidDataException("The generated MP4 changed.");
                Console.WriteLine($"PASS {output.Length} identical video bytes.");
            }
        }
        finally { work.Delete(true); }
    }
}
