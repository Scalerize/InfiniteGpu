namespace InfiniteGPU.Compute.Planning;

/// <summary>Contiguous, non-empty ranges that minimize the largest activation payload. Offsets exclude the header.</summary>
public static class WindowPlanner
{
    public static LayerRange[] Split(IReadOnlyList<long> ends, int maximum)
    {
        if (maximum < 1 || ends.Count < 1) throw new ArgumentException("Expected non-empty input windows.");
        int count = Math.Min(ends.Count, maximum);
        long minimum = 0, prior = 0;
        foreach (long end in ends)
        {
            if (end <= prior) throw new ArgumentException("Invalid window boundary.");
            minimum = Math.Max(minimum, end - prior);
            prior = end;
        }
        long low = minimum, high = prior;
        while (low < high)
        {
            long trial = low + (high - low) / 2;
            int groups = 1;
            long start = 0;
            for (int i = 0; i < ends.Count; i++)
            {
                if (ends[i] - start <= trial) continue;
                if (++groups > count) break;
                start = ends[i - 1];
            }
            if (groups <= count) high = trial;
            else low = trial + 1;
        }
        var result = new LayerRange[count];
        int first = 0;
        for (int i = 0; i < count; i++)
        {
            long start = first == 0 ? 0 : ends[first - 1];
            int last = first;
            int remaining = count - i - 1;
            while (last + 1 < ends.Count - remaining && ends[last + 1] - start <= high) last++;
            result[i] = new(first, last - first + 1);
            first = last + 1;
        }
        if (first != ends.Count) throw new InvalidOperationException("Incomplete window placement.");
        return result;
    }
}
