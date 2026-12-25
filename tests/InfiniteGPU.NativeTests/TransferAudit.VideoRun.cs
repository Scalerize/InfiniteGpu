using System.Text.Json;
using InfiniteGPU.Contracts.Models;

internal static partial class TransferAudit
{
    private sealed record VideoResources(int RuntimeMiB, int AllocationMarginPercent, int MaxStages, int VideoCodecMiB);

    private sealed record VideoRun(int Requested, string? Clip, bool PlanOnly, bool StemOnly,
        VideoResources Resources, PipelineRuntimeLimits Limits)
    {
        internal static VideoRun Read(string[] options)
        {
            int requested = 0;
            int? codec = null, tile = null;
            bool planOnly = false, stemOnly = false;
            string? clip = null, settings = null;
            for (int i = 0; i < options.Length; i++)
            {
                switch (options[i])
                {
                    case "--plan" when !stemOnly: planOnly = true; break;
                    case "--stem" when !planOnly: stemOnly = true; break;
                    case "--settings" when i + 1 < options.Length: settings = options[++i]; break;
                    case "--clip" when i + 1 < options.Length: clip = options[++i]; break;
                    case "--codec" when i + 1 < options.Length: codec = int.Parse(options[++i]); break;
                    case "--tile" when i + 1 < options.Length: tile = int.Parse(options[++i]); break;
                    default:
                        if (i != 0 || !int.TryParse(options[i], out requested))
                            throw new ArgumentException($"Unexpected video setting '{options[i]}'.");
                        break;
                }
            }

            var resources = new VideoResources(256, 0, int.MaxValue, 0);
            var limits = new PipelineRuntimeLimits { MaxOutputMiB = 256, MatrixWorkspaceMiB = 0 };
            if (settings != null)
            {
                using var root = JsonDocument.Parse(File.ReadAllBytes(settings),
                    new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
                var policy = root.RootElement.GetProperty("TaskLimits").GetProperty("Pipelines");
                resources = policy.Deserialize<VideoResources>() ?? throw new InvalidDataException("Missing video resources.");
                limits = policy.Deserialize<PipelineRuntimeLimits>(JsonSerializerOptions.Web)
                    ?? throw new InvalidDataException("Missing worker limits.");
            }
            if (codec.HasValue) resources = resources with { VideoCodecMiB = codec.Value };
            if (tile.HasValue) limits.PrefillChunkTokens = tile.Value;
            limits = limits with { InputPixels = VideoFixture.Side * VideoFixture.Side };
            if (requested < 0 || requested > resources.MaxStages || resources.RuntimeMiB < 1 ||
                resources.VideoCodecMiB < 0 || limits.PrefillChunkTokens < 1)
                throw new ArgumentOutOfRangeException(nameof(options));
            return new(requested, clip, planOnly, stemOnly, resources, limits);
        }
    }
}
