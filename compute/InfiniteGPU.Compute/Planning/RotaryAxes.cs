using System.Text.Json;

namespace InfiniteGPU.Compute.Planning;

/// <summary>Partition of the independent frequency pairs of a rotary attention head.</summary>
public sealed record RotaryAxes(int Time, int Height, int Width, bool Interleaved)
{
    public bool RoundRobin { get; init; }
    internal static RotaryAxes? Read(JsonElement rope, int channels)
    {
        if (!rope.TryGetProperty("mrope_section", out var sizes) || sizes.ValueKind != JsonValueKind.Array ||
            sizes.GetArrayLength() != 3 || sizes.EnumerateArray().Any(v =>
                v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out _))) return null;
        bool interleaved = rope.TryGetProperty("mrope_interleaved", out var flag) && flag.ValueKind == JsonValueKind.True;
        var axes = new RotaryAxes(sizes[0].GetInt32(), sizes[1].GetInt32(), sizes[2].GetInt32(), interleaved);
        // Text uses the same position for all axes and remains usable without a compatible image grid.
        return axes.Fits(channels) ? axes : null;
    }

    internal bool Fits(int channels) => Time > 0 && Height > 0 && Width > 0 &&
        2L * ((long)Time + Height + Width) == channels &&
        (!Interleaved || (3L * Height - 1 <= channels / 2 && 3L * Width <= channels / 2));

    public int Axis(int frequency) => RoundRobin ? NextAvailable(frequency) : Interleaved ? (frequency % 3) switch
    {
        1 when frequency / 3 < Height => 1,
        2 when frequency / 3 < Width => 2,
        _ => 0
    } : frequency < Time ? 0 : frequency < Time + Height ? 1 : 2;

    private int NextAvailable(int frequency)
    {
        if ((uint)frequency >= (long)Time + Height + Width) throw new ArgumentOutOfRangeException(nameof(frequency));
        Span<int> remaining = stackalloc int[] { Time, Height, Width };
        for (int i = 0; i <= frequency; i++)
        {
            int axis = i % 3;
            while (remaining[axis] == 0) axis = (axis + 1) % 3;
            if (i == frequency) return axis;
            remaining[axis]--;
        }
        throw new ArgumentOutOfRangeException(nameof(frequency));
    }
}
