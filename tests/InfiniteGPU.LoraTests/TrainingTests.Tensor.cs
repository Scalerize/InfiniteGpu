using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Storage;
using InfiniteGPU.Compute.Transport;
using InfiniteGPU.Language.Transformer;

namespace InfiniteGPU.LoraTests;

internal static partial class TrainingTests
{
    private enum Family { Rotary, Absolute, PostNorm, LongRope, Gated, Hybrid, SelectiveState }
    private sealed record TensorCase(Family Family = Family.Rotary, bool Tied = true, bool Stream = false,
        int Bytes = 4, int Rank = 4, bool Replay = false);

    internal static async Task VerifyTensorTrainingAsync(CancellationToken ct)
    {
        TensorCase[] cases = [new(), new(Family.Absolute, Tied: false), new(Tied: false, Stream: true),
            new(Bytes: 2), new(Family.PostNorm, Tied: false), new(Tied: false, Rank: 512),
            new(Family.PostNorm, Replay: true), new(Family.LongRope), new(Stream: true, Replay: true),
            new(Family.Gated, Tied: false, Replay: true), new(Family.Hybrid, Tied: false),
            new(Family.Hybrid, Stream: true, Replay: true), new(Family.SelectiveState, Tied: false),
            new(Family.SelectiveState, Stream: true, Replay: true), new(Family.SelectiveState, Bytes: 2),
            new(Family.SelectiveState, Tied: false, Bytes: 2, Replay: true)];
        foreach (var (family, tied, stream, bytes, rank, replay) in cases)
        {
            var state = family == Family.SelectiveState
                ? new SelectiveStateGeometry("backbone.", 7, 3, 4, Bias: !tied, ConvolutionBias: tied, FloatResidual: tied)
                : null;
            using var model = new ModelFixture(tied, layers: 2, absolute: family == Family.Absolute,
                normalized: family == Family.PostNorm, hidden: rank == 512 ? 192 : 24, adaptive: family == Family.LongRope,
                gated: family == Family.Gated, hybrid: family == Family.Hybrid, state: state);
            if (rank == 512) Require(TensorTraining.Tiles(model.Config.Shape, rank) > model.Config.NumHiddenLayers);
            var job = new Workload(64, 8, AdapterRank: rank, WeightBytes: bytes, ReturnToEmbedding: tied)
                { TrainingOnly = true, StreamWeights = stream, CheckpointActivations = replay };
            var root = Directory.CreateTempSubdirectory("InfiniteGPU-TensorUpdates-");
            try
            {
                await using var reference = model.Open(1, job with { CheckpointActivations = false }).Pipeline;
                var (group, peers) = await OpenAsync(4);
                await using var multi = group;
                var initial = await multi.SnapshotAsync(ct);
                AdapterWeights.Compare(AdapterWeights.Read(await reference.SnapshotAsync(ct)), AdapterWeights.Read(initial), 0);
                if (bytes == 4 && (family == Family.Rotary && tied && !replay || state != null && !tied))
                {
                    var profile = peers[^1].TrainingProfile;
                    peers[^1].TrainingProfile = default;
                    peers[0].Before = (_, _) => throw new InvalidDataException("A missing rank was checked after dispatch.");
                    await RejectAsync<NotSupportedException>(() => multi.TrainBatchAsync(Inputs, Rate, 1, ct));
                    peers[0].Before = null;
                    peers[^1].TrainingProfile = profile;
                    using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    peers[1].Before = (request, _) =>
                    {
                        if (request.Op == TensorTraining.Phases.For(model.Config).BackwardFirst) cancel.Cancel();
                        return Task.CompletedTask;
                    };
                    await RejectAsync<OperationCanceledException>(() => multi.TrainBatchAsync(Inputs, Rate, 1, cancel.Token));
                    AdapterWeights.Compare(AdapterWeights.Read(initial), AdapterWeights.Read(await multi.SnapshotAsync(ct)), 0);
                    peers[1].Before = (request, _) => request.Op == DecoderOp.Commit
                        ? throw new IOException("Simulated interrupted commit.") : Task.CompletedTask;
                    await RejectAsync<IOException>(() => multi.TrainBatchAsync(Inputs, Rate, 1, ct));
                    await RejectAsync<InvalidOperationException>(() => multi.SnapshotAsync(ct));
                    peers[1].Before = null;
                    await multi.RestoreAsync(initial, ct);
                }
                // Compare the complete canonical adapter, including replicated A factors and the
                // shared KV head. On the second update both A and B have non-zero gradients.
                double maxLoss = 0, maxGradient = 0, maxWeights = 0;
                for (int step = 0; step < 3; ++step) await CompareAsync(multi, peers, step);
                Require(peers.All(p => p.Definition.Layers.Slice != null));
                var saved = await multi.SnapshotAsync(ct);
                var (restored, newPeers) = await OpenAsync(3);
                await using var resumed = restored;
                await resumed.RestoreAsync(saved, ct);
                await CompareAsync(resumed, newPeers, 3);
                Console.WriteLine($"PASS tensor LoRA 4→3 ranks, {family}, tied={tied}, stream={stream}, " +
                    $"bytes={bytes}, rank={rank}, replay={replay}, max errors loss={maxLoss:E3}, " +
                    $"gradient norm={maxGradient:E3}, factors={maxWeights:E3}.");

                async Task CompareAsync(DecoderPipeline pipeline, TensorWire[] workers, int step)
                {
                    double clip = step % 2 == 0 ? 1e4 : .005;
                    var expected = await reference.TrainBatchAsync(Inputs, Rate, clip, ct);
                    foreach (var worker in workers) worker.ResetTraffic();
                    var actual = await pipeline.TrainBatchAsync(Inputs, Rate, clip, ct);
                    Require(actual.Examples == Tokens && expected.Version == actual.Version && actual.Version == step + 1);
                    foreach (var worker in workers) worker.VerifyTraffic(workers[0].Frames);
                    maxLoss = Math.Max(maxLoss, Math.Abs(expected.Loss - actual.Loss));
                    maxGradient = Math.Max(maxGradient, Math.Abs(expected.GradientNorm - actual.GradientNorm));
                    Require(maxLoss < (bytes == 4 ? 1e-5 : .02) && maxGradient < (bytes == 4 ? 2e-5 : .02));
                    maxWeights = Math.Max(maxWeights, AdapterWeights.Compare(
                        AdapterWeights.Read(await reference.SnapshotAsync(ct)),
                        AdapterWeights.Read(await pipeline.SnapshotAsync(ct)), bytes == 4 ? 2e-6 : .002));
                }
            }
            finally { root.Delete(true); }

            async Task<(DecoderPipeline, TensorWire[])> OpenAsync(int count)
            {
                var policy = new PlacementOptions(count, Tokens) { AllowTensorSlices = true };
                var offers = Enumerable.Range(1, count).Select(i => new WorkerOffer($"PC-{i}", 512L << 20, 1e9, 1e9, .001)
                    { SupportsTensorSlices = true, SupportsTensorTraining = true }).ToArray();
                var plan = PipelinePlanner.Fit(model.Config.Shape, job, offers, count, policy, false, ct);
                Require(plan.Workload == job && plan.Placement?.Stages.Count == count);
                var parts = new List<TensorWire>();
                var probe = new PipelineProbe();
                try
                {
                    foreach (var stage in plan.Placement!.Stages)
                    {
                        var definition = new StageDefinition(model.Config, job, stage.Layers);
                        var path = root.CreateSubdirectory($"{count}-{parts.Count}");
                        await SafeTensorArchive.StageAsync(model, definition, path.FullName, ct);
                        var archive = new SafeTensorArchive(path.FullName);
                        Require(stage.Layers.Slice != null && stage.PeakBytes == definition.PeakBytes);
                        var worker = new DecoderStage(definition, archive, definition.PeakBytes);
                        parts.Add(new TensorWire(new StageProbe(worker, probe)));
                    }
                    return (new DecoderPipeline(parts), parts.ToArray());
                }
                catch
                {
                    foreach (var stage in parts) await stage.DisposeAsync();
                    throw;
                }
            }
        }
    }

    private sealed class TensorWire(StageProbe worker) : IDecoderStage
    {
        public StageDefinition Definition => worker.Definition;
        public DecoderTrainingProfile TrainingProfile { get => worker.TrainingProfile; set => worker.TrainingProfile = value; }
        internal Func<DecoderRequest, CancellationToken, Task>? Before { set => worker.Before = value; }
        private int _calls, _rows, _lengths;
        private long _requests, _replies;
        internal int Frames { get; private set; }

        internal void ResetTraffic()
        {
            _calls = _rows = _lengths = Frames = 0;
            _requests = _replies = 0;
        }

        internal void VerifyTraffic(int frames)
        {
            var shape = Definition.Config.Shape;
            var rank = Definition.Layers.Slice!;
            Require(frames > 1 && _calls == TensorTraining.Calls(shape, Definition.Workload, rank, frames, 1));
            if (Definition.First) return;
            var expected = TensorTraining.WireElements(shape, Definition.Workload, rank, Tokens, 1);
            Require(_requests == expected && _replies == expected);
            Require(_rows == Tokens * TensorCalls.RowsPerPosition(Definition.Config, rank));
            Require(_lengths * sizeof(int) <= TensorTraining.PackedBytes(shape, rank, Tokens, Inputs.Length));
        }

        public async ValueTask<DecoderReply> RunAsync(DecoderRequest request, CancellationToken ct)
        {
            var command = DecoderCodec.ReadRequest(DecoderCodec.Encode(request, Definition.Workload.WeightBytes == 2));
            if (!Definition.First && command.Op != DecoderOp.Restore)
                _rows += DecoderPayload.ValidateFollower(Definition, command);
            var result = await worker.RunAsync(command, ct);
            if (request.Op == DecoderOp.TensorTrainInput) Frames++;
            _calls++;
            _lengths += command.SequenceLengths?.Length ?? 0;
            _requests += command.Activations?.Length ?? 0;
            _replies += result.Activations?.Length ?? 0;
            return DecoderCodec.ReadReply(DecoderCodec.Encode(result, compact: Definition.Workload.WeightBytes == 2));
        }

        public ValueTask DisposeAsync() => worker.DisposeAsync();
    }
}
