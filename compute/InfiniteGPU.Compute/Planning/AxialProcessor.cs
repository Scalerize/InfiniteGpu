using System.Text.Json;

namespace InfiniteGPU.Compute.Planning;

/// <summary>Read the same processing rules during inspection and on the worker. Nested
/// parameters in a combined processor take precedence over a standalone file.</summary>
public readonly record struct AxialProcessor(JsonElement Image, JsonElement Video)
{
    public static IReadOnlyList<string> Files { get; } = Array.AsReadOnly(new[]
    {
        "preprocessor_config.json", "image_processor_config.json", "video_preprocessor_config.json", "processor_config.json"
    });

    public static AxialProcessor Load(string directory)
    {
        AxialProcessor processor = default;
        foreach (var name in Files)
        {
            string path = Path.Combine(directory, name);
            if (!File.Exists(path)) continue;
            using var stream = File.OpenRead(path);
            using var document = JsonDocument.Parse(stream);
            processor = processor.Include(name, document.RootElement);
        }
        return processor;
    }

    public AxialProcessor Include(string file, JsonElement source)
    {
        if (source.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Invalid media processor.");
        if (file == "video_preprocessor_config.json") return this with { Video = source.Clone() };
        if (file != "processor_config.json") return this with { Image = source.Clone() };
        var image = Part("image_processor", Image);
        var video = Part("video_processor", Video);
        if (source.TryGetProperty("max_image_tokens", out _) && !source.TryGetProperty("image_processor", out _))
            image = source.Clone();
        return new(image, video);

        JsonElement Part(string name, JsonElement fallback)
        {
            if (!source.TryGetProperty(name, out var item) || item.ValueKind == JsonValueKind.Null) return fallback;
            if (item.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Invalid media settings.");
            return item.Clone();
        }
    }

    public AxialTowerGeometry Apply(AxialTowerGeometry tower)
    {
        Check(Image);
        Check(Video);
        return tower with
        {
            MaxImageTokens = Positive(Image, "max_image_tokens") ?? tower.MaxImageTokens,
            MaxFrameTokens = Positive(Video, "max_video_frame_tokens") ?? tower.MaxFrameTokens,
            MaxFrames = Positive(Video, "num_frames") ?? tower.MaxFrames
        };

        void Check(JsonElement source)
        {
            if (Mismatch("patch_size", tower.PatchSize) || Mismatch("temporal_patch_size", tower.PatchTemporal) ||
                Mismatch("merge_size", tower.MergeSize))
                throw new InvalidDataException("Media processor and patch projection differ.");
            bool Mismatch(string name, int expected) => Positive(source, name) is { } actual && actual != expected;
        }

        static int? Positive(JsonElement source, string name)
        {
            if (source.ValueKind == JsonValueKind.Undefined || !source.TryGetProperty(name, out var value) ||
                value.ValueKind == JsonValueKind.Null) return null;
            return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int actual) && actual > 0
                ? actual : throw new InvalidDataException($"Invalid processor setting {name}.");
        }
    }
}
