using System.Globalization;
using System.Text.RegularExpressions;

namespace InfiniteGPU.Compute.Models;

internal sealed record GgufVolume(string File, GgufHeader Header);

/// <summary>GGUF file numbers start at one. Embedded split.no and the compact tensor map start at zero.</summary>
internal readonly partial record struct GgufVolumeName(string Stem, int Part, int Count, string Extension)
{
    [GeneratedRegex(@"\A(.+)-([0-9]{5})-of-([0-9]{5})(\.gguf)\z",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex NumberedName();

    internal static bool IsFirst(string name)
    {
        var match = NumberedName().Match(name);
        return match.Success && match.Groups[2].ValueSpan.SequenceEqual("00001") &&
            int.Parse(match.Groups[3].ValueSpan, CultureInfo.InvariantCulture) is > 0 and <= ushort.MaxValue;
    }

    internal static GgufVolumeName Parse(string file)
    {
        var match = NumberedName().Match(file);
        if (!match.Success) return new(Path.GetFileNameWithoutExtension(file), 0, 1, Path.GetExtension(file));
        int index = int.Parse(match.Groups[2].ValueSpan, CultureInfo.InvariantCulture);
        int count = int.Parse(match.Groups[3].ValueSpan, CultureInfo.InvariantCulture);
        if (index < 1 || index > count || count > ushort.MaxValue) throw GgufHeader.Invalid();
        if (count == 1) return new(Path.GetFileNameWithoutExtension(file), 0, 1, Path.GetExtension(file));
        return new(match.Groups[1].Value, index - 1, count, match.Groups[4].Value);
    }

    internal string File(int index) => Count == 1 ? Stem + Extension :
        FormattableString.Invariant($"{Stem}-{index + 1:D5}-of-{Count:D5}{Extension}");
}
