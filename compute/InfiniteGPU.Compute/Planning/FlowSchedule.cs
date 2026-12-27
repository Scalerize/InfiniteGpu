using System.Text.Json.Serialization;

namespace InfiniteGPU.Compute.Planning;

public record FlowSchedule
{
    [JsonPropertyName("_class_name")] public string Scheduler { get; init; } = "UniPCMultistepScheduler";
    public int NumTrainTimesteps { get; init; } = 1000;
    public double FlowShift { get; init; } = 1;
    public double Shift { get; init; } = 1;
    public bool NativeFlow { get; init; }
    public double? HighGuidance { get; init; }
    public double? LowGuidance { get; init; }

    [JsonIgnore] public bool UniPc => Scheduler == "UniPCMultistepScheduler";
    public FlowClock Clock() => new(NumTrainTimesteps, UniPc ? FlowShift : Shift, UniPc, NativeFlow);
    public GuidanceGeometry Guidance(int textLimit) => new(textLimit, false, Clock(), HighGuidance, LowGuidance);
}
