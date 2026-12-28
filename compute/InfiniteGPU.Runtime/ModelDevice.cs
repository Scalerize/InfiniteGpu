using System.Globalization;

namespace InfiniteGPU.Runtime;

/// <summary>A device mentioned by the model is metadata. It cannot reserve hardware or override scheduling.</summary>
public readonly record struct ModelDevice
{
    public string Type { get; }
    public int? Index { get; }

    private ModelDevice(string type, int? index)
    {
        if (type is not ("cpu" or "cuda" or "ipu" or "xpu" or "mkldnn" or "opengl" or "opencl" or
            "ideep" or "hip" or "ve" or "fpga" or "maia" or "xla" or "lazy" or "vulkan" or "mps" or
            "meta" or "hpu" or "mtia") || index is < 0 or > sbyte.MaxValue)
            throw Invalid();
        Type = type;
        Index = index;
    }

    public static ModelDevice Indexed(string type, long index)
    {
        if (index is < 0 or > sbyte.MaxValue) throw Invalid();
        return new(type, (int)index);
    }

    public static ModelDevice Parse(string value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 16) throw Invalid();
        int separator = value.IndexOf(':');
        if (separator < 0) return new(value, null);
        var digits = value.AsSpan(separator + 1);
        if (digits.Length is < 1 or > 3 || digits.Length > 1 && digits[0] == '0') throw Invalid();
        int index = 0;
        foreach (char c in digits)
        {
            if (!char.IsAsciiDigit(c)) throw Invalid();
            index = 10 * index + (c - '0');
        }
        return new(value[..separator], index);
    }

    public override string ToString() =>
        Index is int ordinal ? string.Concat(Type, ":", ordinal.ToString(CultureInfo.InvariantCulture)) : Type;

    private static NotSupportedException Invalid() => new("Unsupported model device.");
}
