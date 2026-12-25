using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Speech;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Pipelines;

internal static class VocoderTests
{
    internal static void Check(string model, int threads, int tile)
    {
        var root = Directory.CreateTempSubdirectory("InfiniteGPU-Vocoder-");
        try
        {
            var reference = Render(100000);
            var tiled = Render(tile);
            if (reference.Length != tiled.Length) throw new InvalidDataException("Tile changed the duration.");
            long squareError = 0, power = 0;
            int maximum = 0;
            for (int i = 0; i < reference.Length; i++)
            {
                int delta = reference[i] - tiled[i];
                squareError += (long)delta * delta;
                maximum = Math.Max(maximum, Math.Abs(delta));
                power += (long)reference[i] * reference[i];
            }
            double relative = Math.Sqrt(squareError / (double)power);
            Console.WriteLine($"Tile {tile}, {tiled.Length:N0} samples, max |PCM difference| {maximum}, relative RMS error {relative:E4}.");
            if (!double.IsFinite(relative) || relative > 0.0002 || maximum > 4)
                throw new InvalidDataException("Decoder edge or numerical mismatch.");
        }
        finally { root.Delete(true); }

        short[] Render(int frames)
        {
            var limits = new PipelineRuntimeLimits { SpeechFrameTile = frames };
            var job = new PipelineJob("test/vits", "", "text-to-audio", 0, [], [], 1, PipelineBundle.Runtime, limits);
            var input = new PipelineParameters(job, new()
            {
                ["text"] = JsonSerializer.SerializeToElement("The little dog likes to run in the snow and play outside with his friends.")
            });
            var reply = PipelineRunner.RunModel(root.FullName, model, input, limits, threads, CancellationToken.None);
            if (!reply.Ok) throw new InvalidOperationException(reply.Error);
            string output = Path.Combine(root.FullName, "result.bin");
            var bytes = File.ReadAllBytes(output);
            File.Delete(output);
            Console.WriteLine($"Frames {frames}, {threads} threads, {reply.Seconds:F3}s, peak {Process.GetCurrentProcess().PeakWorkingSet64 >> 20}MiB.");
            return MemoryMarshal.Cast<byte, short>(bytes.AsSpan(PcmWave.HeaderSize)).ToArray();
        }
    }
}
