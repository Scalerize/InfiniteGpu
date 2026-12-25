using System.Text.Json;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Pipelines.Runtime;

/// <summary>Replay admitted memory and transfer limits offline. Two schedules can be compared without
/// constructing a resident reference model. Only the selected schedule's fixtures are retained.</summary>
internal sealed record AcousticSchedule(PipelineJob Job, PipelineStage[] Stages, int Windows)
{
    internal string? Language { get; init; }
    internal double ScoreError(AcousticSchedule? reference, JsonElement? expected, JsonElement? actual)
    {
        if (expected?.GetRawText() == actual?.GetRawText()) return 0;
        // A different GEMM row count can change floating-point accumulation.
        // At fixed tile geometry, still require identical scores across all cuts.
        if (reference == null || Job.Pipeline != "audio-classification" ||
            reference.Job.Limits!.PrefillChunkTokens == Job.Limits!.PrefillChunkTokens ||
            expected is not { ValueKind: JsonValueKind.Array } a ||
            actual is not { ValueKind: JsonValueKind.Array } b || a.GetArrayLength() != b.GetArrayLength())
            throw new InvalidDataException("A partition changed the acoustic output.");
        double maximum = 0;
        for (int i = 0; i < a.GetArrayLength(); ++i)
        {
            if (a[i].GetProperty("label").GetString() != b[i].GetProperty("label").GetString())
                throw new InvalidDataException("The selected labels or their order changed.");
            maximum = Math.Max(maximum, Math.Abs(a[i].GetProperty("score").GetDouble() - b[i].GetProperty("score").GetDouble()));
        }
        if (!double.IsFinite(maximum) || maximum > 1e-6)
            throw new InvalidDataException($"Audio classification scores differ by {maximum:G5}.");
        return maximum;
    }

    internal static async Task<AcousticSchedule> LoadAsync(string path, string repository, string revision, CancellationToken ct)
    {
        await using var saved = File.OpenRead(path);
        var replay = await JsonSerializer.DeserializeAsync<PipelineParameters>(saved, JsonSerializerOptions.Web, ct);
        if (replay?.Partition == null || replay.Pipeline.Model != repository ||
            replay.Pipeline.Revision != revision || replay.Pipeline.Limits == null ||
            replay.Pipeline.Runtime != InfiniteGPU.Compute.Hub.PipelineBundle.Runtime)
            throw new InvalidDataException("This schedule is for a different checkpoint or worker.");
        return new(replay.Pipeline, replay.Partition.Stages, replay.Partition.MaxWindows)
        {
            Language = replay.Inputs.TryGetValue("language", out var value) ? value.GetString() : null
        };
    }

    internal async Task<(PipelineReply Reply, OfflineStageChain Chain)> ExecuteAsync(
        PipelineNetwork network, Dictionary<string, JsonElement> inputs, byte[] audio, int samples, int threads,
        bool export, bool serial, Func<string, string> work, Func<string, LayerRange, Task<string>> materialize,
        CancellationToken ct)
    {
        var limits = Job.Limits!;
        var wire = SpeechTransfers.Measure(network, samples, limits.SpeechEncoderWindowSeconds,
            limits.SpeechEncoderOverlapMs, Windows) ?? throw new InvalidDataException("Missing acoustic transfer geometry.");
        if (Stages.Length < 2 || Stages.Length == 2 && Windows > 1)
            throw new InvalidDataException("Parallel windows require at least three stages.");
        var chain = new OfflineStageChain(Job, inputs, Stages, Windows, threads, export, work,
            directory => File.WriteAllBytes(Path.Combine(directory, "input.audio"), audio))
            { MaximumConcurrentBranches = serial ? 1 : int.MaxValue };
        PipelineReply? result = null;
        int offset = 0;
        for (int i = 0; i < Stages.Length; i++)
        {
            var range = new LayerRange(Stages[i].First, Stages[i].Count);
            if (range.Start != offset || range.Count <= 0 || range.End > network.Blocks ||
                (range.End == network.Blocks) != (i == Stages.Length - 1))
                throw new InvalidDataException("The schedule has overlapping or missing layers.");
            offset = range.End;
            string model = await materialize($"stage-{i}", range);
            long previous = chain.ActivationBytes;
            result = chain.Run(i, model, true, ct);
            long actual = chain.ActivationBytes - previous;
            long predicted = wire[range.End - 1];
            if (predicted != actual)
                throw new InvalidDataException($"Stage {i} transferred {actual} bytes instead of {predicted}.");
        }
        return (result!, chain);
    }
}
