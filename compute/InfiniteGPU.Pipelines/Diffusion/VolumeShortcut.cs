using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Diffusion;

/// <summary>Add the repeated residual directly through views of the upsampled volume.
/// The first frame corresponds to the last temporal phase of the first source frame.</summary>
internal static partial class VolumeShortcut
{
    internal static void Add(Tensor target, Tensor source, int time, CancellationToken ct)
    {
        using var scope = NewDisposeScope();
        long batch = source.size(0), input = source.size(1), output = target.size(1);
        long frames = source.size(2), height = source.size(3), width = source.size(4);
        if (time is not (1 or 2) || input < 1 || output < 1 || checked(4L * time * output) % input != 0 ||
            !target.shape.AsSpan().SequenceEqual([batch, output, 1 + (frames - 1) * time, height * 2, width * 2]))
            throw new InvalidDataException("Incompatible video shortcut dimensions.");

        if (TryRows(target, source, time, ct)) return;
        long groups = GroupCount(input, output);
        long channels = input / groups, copies = output / groups;
        // Splitting axes only (without combining them) also works on the temporal
        // transpose returned by the batched 2D filter.
        var first = target.narrow(2, 0, 1).view(batch, groups, copies, 1, 1, height, 2, width, 2);
        var rest = frames == 1 ? null : target.narrow(2, 1, (frames - 1) * time)
            .view(batch, groups, copies, frames - 1, time, height, 2, width, 2);

        if (channels == 1 || copies == 1)
        {
            long t = Math.Min(time, channels), y = Math.Min(2, channels / t), x = channels / (t * y);
            var view = source.view(batch, groups, 1, t, y, x, frames, height, width)
                .permute(0, 1, 2, 6, 3, 7, 4, 8, 5);
            first.add_(view.narrow(3, 0, 1).narrow(4, t - 1, 1));
            if (rest is not null) rest.add_(view.narrow(3, 1, frames - 1));
            return;
        }

        // Non-integer channel ratios can still repeat exactly when the subpixel
        // phases compensate. Each column of each group is the same strided view.
        long repetitions = copies * time * 4 / channels;
        var grouped = source.view(batch, groups, channels, frames, height, width);
        for (long c = 0; c < copies; c++)
        for (int phase = 0; phase < 4 * time; phase++)
        {
            ct.ThrowIfCancellationRequested();
            using var batchScope = NewDisposeScope();
            int t = phase / 4, y = phase / 2 % 2, x = phase % 2;
            var plane = grouped.select(2, (c * time * 4 + phase) / repetitions);
            Tensor Select(Tensor grid, int position) =>
                grid.select(8, x).select(6, y).select(4, position).select(2, c);
            if (t == time - 1) Select(first, 0).add_(plane.narrow(2, 0, 1));
            if (rest is not null) Select(rest, t).add_(plane.narrow(2, 1, frames - 1));
        }
    }

    private static long GroupCount(long input, long output)
    {
        while (output != 0) (input, output) = (output, input % output);
        return input;
    }
}
