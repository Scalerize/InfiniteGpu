using System.Text.Json;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.Pipelines.Runtime;

public sealed record PipelineRequest(int Threads, PipelineParameters Parameters);
public sealed record PipelineReply(bool Ok = true, string? Text = null, JsonElement? Json = null,
    string? Format = null, int InputUnits = 0, int OutputUnits = 0, double Seconds = 0, string? Error = null, int? Windows = null)
{
    internal static PipelineReply Data<T>(T value, int inputUnits = 0, int outputUnits = 0) =>
        new(Json: JsonSerializer.SerializeToElement(value, JsonSerializerOptions.Web), InputUnits: inputUnits, OutputUnits: outputUnits);
}

internal sealed record StageContext(string Directory, string Model, ModelWeights Weights, PipelineParameters Parameters,
    PipelineRuntimeLimits Limits, CancellationToken Cancellation)
{
    internal List<long>? FrameEnds { get; } =
        Parameters.Partition is { Index: 0, MaxWindows: > 1, Stages.Length: >= 3 } ? [] : null;
    public string Task => Parameters.Pipeline.Pipeline;
    public int Start => Current?.First ?? 0;
    public int End => Current is { } stage ? checked(stage.First + stage.Count) : int.MaxValue;
    internal long StreamFromBytes => Current?.StreamFromBytes ?? Parameters.StreamFromBytes;
    internal bool StreamDecoder => StreamFromBytes == Compute.Models.ProjectionTiles.All;
    public bool First => Start == 0;
    public bool Last => Parameters.Partition is not { } p || p.Index == p.Stages.Length - 1;
    internal bool MultiBlockStage => Parameters.Partition is { Stages.Length: > 1 } && End - Start > 1;
    public string InputPath => Path.Combine(Directory, "input.activation");
    public string OutputPath => Path.Combine(Directory, "result.bin");
    public string Text(string name) => Parameters.Inputs.TryGetValue(name, out var text) && text.ValueKind == JsonValueKind.String
        ? text.GetString()! : throw new InvalidDataException($"Missing {name}.");
    public bool Runs(int index) => index >= Start && index < End;
    private PipelineStage? Current => Parameters.Partition is { } p ? p.Stages[p.Index] : null;
}
