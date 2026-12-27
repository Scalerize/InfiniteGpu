namespace InfiniteGPU.Compute.Planning;

/// <summary>The same noise schedule fixes admission, handoff and worker timesteps.</summary>
public sealed record FlowClock(int NumTrainTimesteps, double Shift, bool UniPc, bool NativeFlow)
{
    // Time is quantized to the scheduler's integer clock before comparing the
    // expert boundary. Monotonicity gives one cut, even with repeated ticks.
    public int Split(int steps, double threshold)
    {
        if (steps <= 0 || !double.IsFinite(Shift) || Shift <= 0 || NumTrainTimesteps <= 1)
            throw new InvalidDataException("Invalid flow clock.");
        if (!(threshold > 0 && threshold < 1)) throw new InvalidDataException("Invalid flow boundary.");
        int left = 0, right = steps;
        double limit = threshold * NumTrainTimesteps;
        while (left < right)
        {
            int middle = left + (right - left) / 2;
            if ((int)Time(steps, middle) < limit) right = middle;
            else left = middle + 1;
        }
        return left;
    }

    // The native scheduler starts from float32(1 - 1/N), then forms N inference
    // intervals in float64. Its integer clock is cast before storing the float32
    // noise levels. Diffusers uses a different starting point and endpoint.
    public double Grid(int steps, int index, bool uniform)
    {
        double shift = Shift;
        if (index == steps) return 0;
        if (uniform)
        {
            float raw = (float)(1 - (double)index / steps);
            return (float)shift * raw / (1 + (float)(shift - 1) * raw);
        }
        if (NativeFlow)
        {
            double raw = (float)(1 - 1d / NumTrainTimesteps) * (1 - (double)index / steps);
            return raw * shift / (1 + (shift - 1) * raw);
        }
        double v = 1 - index * (1 - 1d / NumTrainTimesteps) / (UniPc ? steps : Math.Max(1, steps - 1));
        return UniPc && index == 0 ? 1 - 1e-6 : v * shift / (1 + (shift - 1) * v);
    }

    public double Time(int steps, int index, bool uniform = false)
    {
        double value = Grid(steps, index, uniform);
        return uniform ? (float)value * NumTrainTimesteps : value * NumTrainTimesteps;
    }
}
