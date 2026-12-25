using System.Text.Json;

namespace InfiniteGPU.Compute.Planning;

public readonly record struct CodebookSampling(double Temperature, int TopK, double Penalty, int Window)
{
    private sealed record Settings(double? AudioTemperature, int? AudioTopK, double? AudioRepetitionPenalty,
        int? AudioRepetitionWindow);

    private static readonly JsonSerializerOptions Options = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    public static CodebookSampling Greedy => new(0, 0, 1, 64);

    public static CodebookSampling Read(string directory)
    {
        string file = Path.Combine(directory, "generation_config.json");
        return File.Exists(file) ? Parse(File.ReadAllBytes(file)) : Greedy;
    }

    public static CodebookSampling Parse(ReadOnlySpan<byte> json)
    {
        var settings = JsonSerializer.Deserialize<Settings>(json, Options)
            ?? throw new InvalidDataException("Missing codebook generation settings.");
        int top = settings.AudioTopK ?? 0;
        // A top-k filter on its own samples at unit temperature. An explicit zero remains greedy.
        double temperature = settings.AudioTemperature ?? (top > 0 ? 1 : 0);
        var result = new CodebookSampling(temperature, top, settings.AudioRepetitionPenalty ?? 1,
            settings.AudioRepetitionWindow ?? Greedy.Window);
        result.Validate();
        return result;
    }

    internal void Validate()
    {
        if (!double.IsFinite(Temperature) || Temperature < 0 || TopK < 0 || Window < 0 ||
            !double.IsFinite(Penalty) || Penalty <= 0)
            throw new InvalidDataException("Invalid codebook generation settings.");
    }
}
