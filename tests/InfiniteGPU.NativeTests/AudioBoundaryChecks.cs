using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Pipelines.Runtime;
using InfiniteGPU.Pipelines.Speech;
using static TorchSharp.torch;

internal static class AudioBoundaryChecks
{
    internal static void Verify()
    {
        Channels();
        WaveHeaderChecks.Verify();
        FlacChecks.VerifyAlignment();
        ResamplingChecks.Verify();
        WaveformSourceChecks.Verify();
        SpeechFrameChecks.Verify();
        set_num_threads(1);
        using var inference = inference_mode();
        long baseline = Tensor.TotalCount;
        var folder = Directory.CreateTempSubdirectory("InfiniteGPU-AudioBoundaries-");
        try
        {
            using var scope = NewDisposeScope();
            Intervals();
            Activations(folder.FullName);
        }
        finally { folder.Delete(true); }
        if (Tensor.TotalCount != baseline) throw new InvalidDataException("Leaked bounded activations.");
        Console.WriteLine("PASS separate channels, read-only mono reuse, interval overlap, malformed activations before allocation.");
    }

    private static void Channels()
    {
        var limits = new PipelineRuntimeLimits();
        byte[] stereo = AudioChecks.Wave(1, 16, 16000, 2, [0, 0, 0, 64]);
        using var separate = new WaveformSource(new MemoryStream(stereo), 16000, 160, limits, default, channels: 2);
        if (separate.Read(0, 160).ContainsAnyExcept(0f) || separate.Read(0, 160, 1).ContainsAnyExcept(.5f) ||
            !WaveReference.Decode(stereo, 16000, limits, default).All(x => x == .25f))
            throw new InvalidDataException("The selected channels were mixed.");
        using var expansion = new WaveformSource(new MemoryStream(AudioChecks.Wave(1, 16, 16000, 1, [0, 64])),
            48000, 480, limits, default, channels: 2);
        if (expansion.Length != 480 || !expansion.Read(0, 480).Overlaps(expansion.Read(0, 480, 1)))
            throw new InvalidDataException("Mono expansion should share one resampled buffer.");
        Reject(() => new WaveformSource(new MemoryStream(stereo), 16000, 160, limits, default, channels: 3));
        try { using var cancelled = new WaveformSource(new MemoryStream(stereo), 16000, 160, limits, new(true), channels: 2); }
        catch (OperationCanceledException) { return; }
        throw new InvalidDataException("Cancelled input was decoded.");
    }

    private static void Intervals()
    {
        var basis = new CodecEncoderGeometry([], 48000, 1, 17, 7, 5, 0, 0, 0, false, false, false, false, true);
        foreach (int length in new[] { 1, 2, 4, 17, 18, 19, 127, 219 })
        foreach (int chunk in new[] { 0, 1, 7, 16, 17, 53 })
        foreach (int step in chunk == 0 ? new[] { 0 } : new[] { 1, (chunk + 1) / 2, chunk })
        {
            var shape = basis with { Chunk = chunk, ChunkStride = step };
            using var tracks = new WaveformSource(new float[length]);
            int offset = 0, rows = 0;
            while (offset < length)
            {
                using var scope = NewDisposeScope();
                int previous = offset;
                var tile = CodecWindow.Read(tracks, shape, 2, ref offset);
                if (offset <= previous || tile.Count <= 0 ||
                    tile.First + tile.Count > shape.Frames(tile.Value.size(2)))
                    throw new InvalidDataException("Invalid short or overlapping codec interval.");
                rows += tile.Count;
            }
            if (rows != shape.Frames(length))
                throw new InvalidDataException("Duplicated or missing waveform features.");
        }
    }

    private static void Activations(string root)
    {
        File.WriteAllBytes(Path.Combine(root, "model.safetensors"), HubClient.CompactHeader([]));
        using var weights = new ModelWeights(new SafeTensorArchive(root), CancellationToken.None);
        var limits = new PipelineRuntimeLimits();
        var job = new PipelineJob("test/bounds", "", "feature-extraction", 0, [], [], 1, PipelineBundle.Runtime, limits);
        PipelineStage[] stages = [new(0, 1, 0, 0), new(1, 1, 0, 0)];
        var front = new StageContext(root, root, weights, new(job, [], new(stages, 0)), limits, default);
        var end = front with { Parameters = new(job, [], new(stages, 1)) };
        using (var stream = new ActivationStream(front, true)) stream.Write(ones(1, 2, 7), tensor(new[] { 0, 7 }));
        File.Move(front.OutputPath, end.InputPath);
        var bounds = ActivationLimit.Integers(2);
        foreach (var invalid in new[] { ActivationLimit.Floats(2, 2, 7), ActivationLimit.Integers(14),
            ActivationLimit.Floats(3, 2, 6) })
        {
            using var stream = new ActivationStream(end, false);
            long previous = Tensor.TotalCount;
            Reject(() => stream.ReadBounded(invalid, bounds));
            if (Tensor.TotalCount != previous) throw new InvalidDataException("Invalid tensor was allocated.");
        }
        using var valid = new ActivationStream(end, false);
        var tile = WaveformTile.Read(valid, false, 2, 7);
        if (tile.Count != 7 || tile.First != 0) throw new InvalidDataException("Valid interval rejected.");
        valid.ExpectEnd();
    }

    private static void Reject(Action action)
    {
        try { action(); }
        catch (InvalidDataException) { return; }
        throw new InvalidDataException("Expected a bounded audio rejection.");
    }
}
