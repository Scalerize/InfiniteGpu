using System.Text.Json.Serialization;

namespace InfiniteGPU.Contracts.Models;

/// <summary>Minimum graph semantics and dense wire types. Exact kernels and device placement are checked locally.</summary>
public sealed record KernelProfileDto(
    [property: JsonPropertyName("version")] int Version,
    [property: JsonPropertyName("operators")] int Operators,
    [property: JsonPropertyName("types")] int Types)
{
    public const int Revision = 1;

    public static KernelProfileDto ManagedRegion { get; } =
        new(Revision, SpecializedShapes, 0) { CpuOnly = true };

    [JsonPropertyName("cpuOnly"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool CpuOnly { get; init; }
    // Optional on tasks only. Strip this when projecting graph requirements onto
    // another program, which can have very different arithmetic and tensor sizes.
    [JsonPropertyName("work"), JsonPropertyOrder(-1), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public GraphWorkloadDto? Work { get; init; }

    public static KernelProfileDto? WithWork(KernelProfileDto? profile, GraphWorkloadDto? work)
    {
        if (work == null || profile?.CpuOnly == true)
            return profile?.Work == null ? profile : profile with { Work = null };
        // Even when there are no special kernels, the estimate uses shape specialization.
        return (profile ?? new(Revision, SpecializedShapes, 0)) with { Work = work };
    }
    public const string Marker = "\"kernelProfile\":{";

    public const int Capture = 1;
    public const int BFloat16 = 2;
    public const int LocalFunctions = 4;
    public const int ControlFlow = 8;
    public const int DenseSequences = 16;
    public const int Attention = 32;
    public const int Quantized = 64;
    public const int ShapeConstraints = 128;
    public const int SpecializedShapes = 256;
    internal const int Supported = Capture | BFloat16 | LocalFunctions | ControlFlow | DenseSequences |
        Attention | Quantized | ShapeConstraints | SpecializedShapes;

    // Bit N represents ONNX TensorProto.DataType N. Packed weights stay internal to a stage.
    internal const int TransferTypes = 0x13efe;
    public static bool CanTransfer(int type) => type is > 0 and < 32 && (TransferTypes & (1 << type)) != 0;

    public bool IsValid() => Version == Revision && Operators != 0 &&
        (Operators & ~Supported) == 0 && (Types & ~TransferTypes) == 0 &&
        (!CpuOnly || (Operators & SpecializedShapes) != 0) &&
        (Work == null || !CpuOnly && Work.Valid);

    public static bool ReservesAccelerator(bool gpu, bool npu, long videoBytes) => gpu || npu || videoBytes > 0;
    public bool AllowsPlacement(bool gpu, bool npu) => AllowsPlacement(gpu, npu, 0);
    public bool AllowsPlacement(bool gpu, bool npu, long videoBytes) =>
        !CpuOnly || !ReservesAccelerator(gpu, npu, videoBytes);

    // The source may contain operations absent from a particular stage. Keep the
    // original requirements for every replica without demanding identical flags.
    public static KernelProfileDto? Merge(KernelProfileDto? declared, KernelProfileDto? observed)
    {
        if (declared?.IsValid() == false || observed?.IsValid() == false)
            throw new ArgumentException("Unsupported graph runtime requirements.");
        if (declared == null) return observed;
        if (observed == null) return declared;
        return new(Revision, declared.Operators | observed.Operators, declared.Types | observed.Types)
        {
            CpuOnly = declared.CpuOnly || observed.CpuOnly
        };
    }

    public static KernelProfileDto ForCapture(KernelProfileDto? graph) =>
        graph == null ? new(Revision, Capture, 0) : graph with { Operators = graph.Operators | Capture };
}

/// <summary>Canonical capability advertised by a desktop at connection time, independent of GPU eligibility.</summary>
public sealed record KernelRuntimeDto(string Runtime, KernelProfileDto Profile)
{
    public const string DesktopVersion = "1.24.4";
    public const string CpuVersion = "1.32.0";
    public const int DesktopOpset = 25;
    public string? CpuExtension { get; init; }
    public static KernelRuntimeDto Current { get; } = new(DesktopVersion,
        new(KernelProfileDto.Revision, KernelProfileDto.Supported, KernelProfileDto.TransferTypes))
        { CpuExtension = CpuVersion };

    public bool Supports(KernelProfileDto required) =>
        required.IsValid() && Runtime == DesktopVersion && CpuExtension == CpuVersion && Profile is not null &&
        Profile.Version == required.Version && (Profile.Operators & required.Operators) == required.Operators &&
        (Profile.Types & required.Types) == required.Types;
}
