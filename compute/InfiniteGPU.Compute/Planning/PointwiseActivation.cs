using System.Diagnostics.CodeAnalysis;

namespace InfiniteGPU.Compute.Planning;

public enum PointwiseKind : byte
{
    Unknown, Gelu, TanhGelu, QuickGelu, Relu, SquaredRelu, Silu, Tanh, Sigmoid, Mish, Identity
}

/// <summary>One spelling table for the checkpoint loader, workspace planner and native worker.</summary>
public static class PointwiseActivation
{
    internal static bool Supports([NotNullWhen(true)] string? name) => Parse(name) != PointwiseKind.Unknown;

    public static PointwiseKind Parse(string? name) => name switch
    {
        "gelu" or "gelu_python" => PointwiseKind.Gelu,
        "gelu_new" or "gelu_pytorch_tanh" or "gelu_fast" => PointwiseKind.TanhGelu,
        "quick_gelu" => PointwiseKind.QuickGelu,
        "relu" => PointwiseKind.Relu,
        "relu2" => PointwiseKind.SquaredRelu,
        "silu" or "swish" => PointwiseKind.Silu,
        "tanh" => PointwiseKind.Tanh,
        "sigmoid" => PointwiseKind.Sigmoid,
        "mish" => PointwiseKind.Mish,
        "linear" or "identity" => PointwiseKind.Identity,
        _ => PointwiseKind.Unknown
    };
}
