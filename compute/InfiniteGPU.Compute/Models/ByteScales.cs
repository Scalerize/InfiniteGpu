namespace InfiniteGPU.Compute.Models;

/// <summary>Scale geometry is part of the checkpoint. A scalar and a one-element
/// vector carry the same value but have different physical manifests.</summary>
public enum ScaleLayout : byte { Grid, Scalar, Vector }

public enum ActivationPrecision : byte { Int8, E4M3 }

/// <summary>Without a stored input scale, one scale is computed for each token
/// and each group of columns. A zero group size denotes the full token.</summary>
public sealed record ActivationLayout(ActivationPrecision Precision, int GroupSize = 0,
    string? ScaleType = null, bool Vector = false)
{
    internal void Validate()
    {
        if (!Enum.IsDefined(Precision) || GroupSize < 0 ||
            (ScaleType == null ? Vector : GroupSize != 0 || !ByteScales.IsReal(ScaleType)))
            throw new InvalidDataException("Invalid input quantization.");
    }
}

public sealed record ByteScales(int Rows, ScaleLayout Layout, ActivationLayout? Input = null)
{
    internal static bool IsReal(string type) => type is "BF16" or "F16" or "F32";

    internal void Validate()
    {
        if (!Enum.IsDefined(Layout) || (Layout == ScaleLayout.Grid ? Rows <= 0 : Rows != 0))
            throw new InvalidDataException("Invalid weight scale grid.");
        Input?.Validate();
    }
}

/// <summary>Runtime calibration of a frozen linear operator, independent of how its weights are held.</summary>
public readonly record struct ActivationQuantization(ActivationPrecision Precision, int GroupSize, float? Scale);
