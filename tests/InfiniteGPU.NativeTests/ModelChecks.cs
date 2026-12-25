using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Pipelines;
using InfiniteGPU.Pipelines.Runtime;

internal static class ModelChecks
{
    internal static string Run(string model, string task, string input, string[] options)
    {
        int? tile = null;
        if (options is ["--tile", var tokens, ..])
        {
            tile = int.Parse(tokens);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(tile.Value);
            options = options[2..];
        }
        string definition = File.Exists(Path.Combine(model, "model_index.json")) ? "model_index.json" : "config.json";
        using var config = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(model, definition)));
        var archive = new SafeTensorArchive(model);
        var schema = TensorSchema.Bind(config.RootElement, archive.Tensors);
        if (!schema.Program.Supports(task)) throw new InvalidDataException(TensorProgram.WrongTask);
        var network = schema.Network;
        var layout = network.Measure(archive.Tensors, 0);
        network = layout.Network;
        int count = options.Length == 0 ? Math.Min(network.Blocks, 3) : int.Parse(options[0]);
        int threads = options.Length > 1 ? int.Parse(options[1]) : 4;
        var limits = new PipelineRuntimeLimits
        {
            DiffusionSteps = 3, DiffusionGuidance = 3, DiffusionSeed = 1234, DiffusionTextLength = 32,
            DiffusionImageWidth = 64, DiffusionImageHeight = 64,
            DiffusionVideoWidth = 96, DiffusionVideoHeight = 64, DiffusionVideoFrames = 9
        };
        if (tile.HasValue) limits = limits with { PrefillChunkTokens = tile.Value };
        var job = new PipelineJob("test/checkpoint", "", task, 0, [], [], 32, PipelineBundle.Runtime, limits);
        var inputs = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(input.StartsWith('{') ? input : File.ReadAllText(input))!;
        var plan = PipelinePlanner.PlaceBlocks(layout, 1, long.MaxValue, count, count, new long[network.Blocks]);
        var stages = plan.Select(s => new PipelineStage(s.Range.Start, s.Range.Count, s.MemoryBytes, s.DownloadBytes)).ToArray();
        string? media = options.Length > 2 ? options[2] : null;
        string original = Execute([]);
        if (count > 1)
        {
            string partitioned = Execute(stages);
            if (original != partitioned) throw new InvalidOperationException("Different partitioned output.");
            Console.WriteLine($"PASS {task} exact output equality across {count} partial checkpoints.");
        }
        Console.WriteLine(original[..Math.Min(original.Length, 500)]);
        return original;

        string Execute(PipelineStage[] stages)
        {
            var temp = Directory.CreateTempSubdirectory("InfiniteGPU-Native-");
            try
            {
                if (media != null)
                {
                    if (Directory.Exists(media))
                    {
                        var voice = job with { Pipeline = "text-to-audio" };
                        var request = new PipelineParameters(voice,
                            new() { ["text"] = JsonSerializer.SerializeToElement(
                                options is [_, _, _, "long"] ? AudioFixture.LongForm : "Hello, welcome to the test.") });
                        PipelineRunner.RunModel(temp.FullName, media, request, limits, threads, CancellationToken.None);
                        string clip = Path.Combine(temp.FullName, "result.bin");
                        if (options.Length > 3 && options[3] != "long")
                            File.WriteAllBytes(clip, AudioFixture.RepeatAudio(File.ReadAllBytes(clip), int.Parse(options[3])));
                        File.Move(clip, Path.Combine(temp.FullName, "input.audio"));
                    }
                    else
                    {
                        string kind = Path.GetExtension(media).ToLowerInvariant() switch
                        {
                            ".wav" => "audio", ".mp4" or ".webm" or ".avi" or ".mov" => "video", _ => "image"
                        };
                        File.Copy(media, Path.Combine(temp.FullName, "input." + kind));
                    }
                }
                var output = Path.Combine(temp.FullName, "result.bin");
                PipelineReply reply = new(false);
                for (int i = 0; i < Math.Max(1, stages.Length); i++)
                {
                    var parameters = new PipelineParameters(job, inputs, stages.Length == 0 ? null : new(stages, i));
                    var source = model;
                    if (stages.Length > 0 || schema.ResolvedConfig != null)
                    {
                        source = Directory.CreateDirectory(Path.Combine(temp.FullName, $"stage-{i}")).FullName;
                        var range = stages.Length > 0 ? plan[i].Range : new LayerRange(0, network.Blocks);
                        LocalCheckpoint.Materialize(archive, network, range, model, source);
                        if (schema.ResolvedConfig != null)
                            File.WriteAllBytes(Path.Combine(source, "config.json"), schema.ResolvedConfig);
                    }
                    reply = PipelineRunner.RunModel(temp.FullName, source, parameters, limits, threads, CancellationToken.None);
                    using var process = Process.GetCurrentProcess();
                    Console.WriteLine($"Stage {i} {reply.Seconds:F3}s {reply.Format} peak={process.PeakWorkingSet64 >> 20}MiB commit={process.PeakPagedMemorySize64 >> 20}MiB");
                    if (i + 1 < stages.Length) File.Move(output, Path.Combine(temp.FullName, "input.activation"), true);
                }
                if (!reply.Ok) throw new InvalidOperationException(reply.Error);
                if (reply.Format == "mp4") VideoChecks.VerifyGenerated(output, limits);
                if (reply.Format == "png")
                {
                    using var image = SkiaSharp.SKBitmap.Decode(output);
                    if (task is "depth-estimation" or "image-segmentation")
                    {
                        using var reference = SkiaSharp.SKBitmap.Decode(media!);
                        if (image.Width != reference.Width || image.Height != reference.Height)
                            throw new InvalidDataException("Predicted image resolution differs from its input.");
                        int colors = image.Pixels.Distinct().Count();
                        if (colors < 2) throw new InvalidDataException("Constant pixel prediction.");
                        Console.WriteLine($"Raster levels: {colors}.");
                    }
                    else if (image == null || image.Width != limits.DiffusionImageWidth || image.Height != limits.DiffusionImageHeight)
                        throw new InvalidDataException("Mismatched generated PNG dimensions.");
                    Console.WriteLine($"Decoded PNG {image.Width}x{image.Height}.");
                }
                if (File.Exists(output)) return Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(output)));
                return reply.Text ?? reply.Json?.GetRawText() ?? throw new InvalidOperationException("Missing result.");
            }
            finally { temp.Delete(true); }
        }
    }
}
