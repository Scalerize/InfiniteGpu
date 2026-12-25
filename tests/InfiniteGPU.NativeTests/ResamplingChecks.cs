using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Speech;

internal static class ResamplingChecks
{
    internal static void Verify()
    {
        AudioChecks.VerifyBudget();
        const int rate = 16000, frames = 1001;
        var equal = WaveformBudget.Estimate(44 + frames, rate, 1, rate, rate);
        if (equal != new WaveformBudget(frames, frames * sizeof(float)))
            throw new InvalidDataException("A redundant resampling buffer was reserved.");
        int comparisons = 0;
        double max = 0;
        foreach (var (from, to) in new[] { (8000, 48000), (16000, 16000), (44100, 16000), (48000, 22050),
            (95999, 16000), (96000, 8000), (16000, 44100), (44101, 48000) })
        {
            // Basis vectors exercise end effects, short inputs and exact phase repetition.
            foreach (int count in new[] { 1, 23, 1009 })
            {
                var values = new float[count];
                values[0] = 1;
                values[count / 2] += .5f;
                values[^1] -= .25f;
                var output = WaveReference.Resample(values, from, to, default);
                if (from == to && !ReferenceEquals(values, output))
                    throw new InvalidDataException("An unnecessary resampling copy was allocated.");
                if (output.Length != (int)Math.Ceiling((double)count * to / from))
                    throw new InvalidDataException("Incorrect resampled length.");
                for (int i = 0; i < output.Length; i++)
                {
                    double expected = from == to ? values[i] : Reference(values, from, to, i);
                    max = Math.Max(max, Math.Abs(expected - output[i]));
                    comparisons++;
                }
            }
        }
        if (!(max < 2e-6)) throw new InvalidDataException($"Resampling drift {max}.");
        Console.WriteLine($"PASS polyphase edges, rational ratios, {comparisons} coefficients, max={max:G5}.");
    }

    private static double Reference(float[] source, int from, int to, int index)
    {
        double center = index * (double)from / to;
        double cutoff = .96 * Math.Min(1, (double)to / from);
        int radius = (int)Math.Ceiling(16 / cutoff);
        double total = 0, sum = 0;
        for (int j = (int)center - radius + 1; j <= (int)center + radius; ++j)
        {
            double distance = j - center;
            double radians = Math.PI * cutoff * distance;
            double coefficient = .5 * (1 + Math.Cos(Math.PI * distance / radius)) *
                (distance == 0 ? 1 : Math.Sin(radians) / radians);
            total += coefficient;
            if ((uint)j < source.Length) sum += source[j] * coefficient;
        }
        return sum / total;
    }
}
