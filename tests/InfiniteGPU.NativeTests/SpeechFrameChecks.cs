using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Pipelines.Speech;

internal static class SpeechFrameChecks
{
    internal static void Verify()
    {
        int cases = 0;
        foreach (var overlap in new[] { 0, 5, 20, 800 })
        {
            Validate(320, 400, n => 1 + Math.Max(0, n - 400) / 320); // convolutional waveform
            Validate(320, 560, n => Math.Max(1, (1 + Math.Max(0, n - 400) / 160) / 2)); // stacked mel
            Validate(1280, 160, n => Math.Max(1, (n / 160 + 7) / 8)); // centered spectral blocks
            foreach (int reduction in new[] { 1, 2, 4 })
                Validate(320 * reduction, ZipformerGeometry.Receptive, n =>
                {
                    int mel = Math.Max(9, (int)(((long)n + 80) / 160));
                    int bank = ((mel - 2 - 3) / 2 + 1) - 2;
                    return (bank + reduction - 1) / reduction;
                });

            void Validate(int hop, int receptive, Func<int, int> length)
            {
                var policy = new PipelineRuntimeLimits { SpeechEncoderWindowSeconds = 1, SpeechEncoderOverlapMs = overlap };
                var windows = SpeechWindows.Create(policy, 16000, hop, receptive);
                int seam = windows.Step * 3;
                foreach (int n in new[] { 1, receptive, receptive - 1, seam - 1, seam, seam + 1, seam + receptive - 1,
                    seam + receptive, seam + receptive + 1, seam + hop - 1, seam + 8 * hop + 43 })
                {
                    var centers = new float[n];
                    int total = length(n), consumed = 0, emitted = 0, pieces = 0;
                    for (int position = 0; position < n; position += windows.Step)
                    {
                        int count = windows.Count(n, position);
                        if (count == 0) break;
                        var clip = windows.Read(centers, position, out int first);
                        if (first + count > length(clip.Length) || consumed != position / hop ||
                            count > windows.Frames || length(clip.Length) > windows.Frames + 1)
                            throw new InvalidDataException("A frame crosses a seam without the required input context.");
                        consumed += count;
                        emitted += length(clip.Length);
                        ++pieces;
                    }
                    if (consumed != total) throw new InvalidDataException("A frame was lost or counted twice.");
                    if (windows.Total(n, x => length(x)) != (pieces, emitted))
                        throw new InvalidDataException("The scheduler and encoder disagree on the activation rows.");
                    cases++;
                }
                // Validate the last part of long recordings without allocating them.
                long last = (long)(length(int.MaxValue) - 1) / (windows.Step / hop) * windows.Step;
                if (last / hop + windows.Count(int.MaxValue, last) != length(int.MaxValue))
                    throw new InvalidDataException("Frame count overflow near the processing limit.");
            }
        }
        var maximum = SpeechWindow.Create(int.MaxValue, int.MaxValue, 384000, 320, 400);
        if (maximum.MaximumSamples > Array.MaxLength || maximum.Frames != Array.MaxLength / 320 ||
            maximum.Step < 1 || maximum.Count(Array.MaxLength, 0) <= 0)
            throw new InvalidDataException("A configured long window overflowed the addressable sample range.");
        Console.WriteLine($"PASS {cases} window seams and 24 long-duration bounds with zero and positive overlap.");
    }
}
