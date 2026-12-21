using System.Text.Json;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.KernelTests;

/// <summary>A deterministic, ordered transport. Every stage rejects overlapping operations and stale KV positions.</summary>
internal static partial class BatchChecks
{
    private static readonly int[][] Inputs =
    [
        [1, 2, 1, 4, 3, 5, 6, 8, 3, 20, 1, 3, 7, 45, 70, 5, 2], [9], [1, 11], [8],
        [0, 3, 7, 4, 31], [5, 11, 6], [1, 3, 5, 2, 8, 91, 4, 0], [1, 9], [9]
    ];

    public static async Task RunAsync(CancellationToken ct)
    {
        foreach (var (stages, slots, projectFirst, training) in new[]
        {
            (1, 1, false, false), (1, 4, false, false), (2, 2, false, false), (2, 3, true, false),
            (3, 3, false, false), (4, 4, true, false), (3, 4, true, true)
        })
        {
            var (pipeline, peers, probe) = Open(stages, slots, projectFirst, training);
            await using var release = pipeline;
            int window = training ? 1 : slots;
            if (window > 1 && stages > 1)
            {
                var firstStage = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var secondStage = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                int firstStageCalls = 0;
                peers[0].Before = (request, token) =>
                {
                    if (request.Op != DecoderOp.Decode || Interlocked.Increment(ref firstStageCalls) != 2)
                        return Task.CompletedTask;
                    firstStage.TrySetResult();
                    return secondStage.Task.WaitAsync(token);
                };
                peers[1].Before = (_, token) =>
                {
                    secondStage.TrySetResult();
                    return firstStage.Task.WaitAsync(token);
                };
            }
            var rows = new List<BatchToken>();
            int completed = 0;
            await foreach (var item in pipeline.GenerateBatchAsync(Inputs, 6, ct))
            {
                rows.Add(item);
                if (!item.Final) continue;
                completed++;
                Check(peers.All(p => p.Released >= completed), "Final was emitted before release.");
            }
            Check(completed == Inputs.Length, "Wrong number of completed prompts.");
            Check(peers.All(p => p.Active == 0 && p.Peak <= window && p.Released == Inputs.Length), "Cache ownership.");
            Check(probe.Peak <= stages, "Concurrent RPC limit.");
            if (window > 1)
            {
                Check(rows[0].Sequence != 0, "A long prompt blocked a shorter prompt.");
                if (stages > 1) Check(probe.Peak >= 2, "No overlap across stages.");
            }
            if (window == 1) Check(peers.All(p => p.Peak == 1), "Single slot unexpectedly multiplexed.");
            Check(peers[^1].Skipped > 0 && peers.Take(stages - 1).All(p => p.Skipped == 0), "Projection policy.");
            for (int i = 0; i < Inputs.Length; ++i)
            {
                var expected = new List<PredictedToken>();
                await foreach (var value in pipeline.GenerateAsync(Inputs[i], 6, ct)) expected.Add(value);
                var actual = rows.Where(x => x.Sequence == i).ToArray();
                Check(expected.SequenceEqual(actual.Select(t => t.Token)), "A prompt differs from GenerateAsync.");
                Check(actual.Select(x => x.Position).SequenceEqual(Enumerable.Range(0, expected.Count)),
                    "Generated positions were reordered.");
                Check(actual[^1].Final && !actual[..^1].Any(x => x.Final), "Bad final token.");
            }
            Check(rows.Single(x => x.Sequence == 1).Token.Id == 10 && rows.Single(x => x.Sequence == 2).Token.Id == 12,
                "EOS was not included.");
            var boundary = await ReadAsync(pipeline, [new int[64]], 1, ct);
            Check(boundary is [{ Sequence: 0, Position: 0, Final: true }], "Invalid exact context boundary.");
            Console.WriteLine(JsonSerializer.Serialize(new { stages, slots, projectFirst, training, probe.Peak, tokens = rows.Count }));
        }
        await VerifyFailuresAsync(ct);
        await VerifyPressureAsync(ct);
        await VerifyEarlyStopAsync(ct);
        await VerifyTerminationAsync(ct);
        await VerifyOrderedPrefillAsync(ct);
        Console.WriteLine("PASS batch decoding, admission limits, EOS, cancellation, backpressure and recovery.");
    }

    private static async Task VerifyTerminationAsync(CancellationToken ct)
    {
        var (pipeline, peers, _) = Open(3, 3, false, false);
        await using var release = pipeline;
        // The model increments the last token. The first two inputs stop at different
        // configured EOS values, the third at context, the fourth at a user marker.
        int[][] inputs = [[8], [11], new int[64], [20]];
        int[] counts = new int[inputs.Length];
        var terminal = new HashSet<int>();
        await foreach (var item in pipeline.GenerateBatchAsync(inputs, 64, ct,
            (row, id) => row == 3 && id == 23, stopAtContext: true))
        {
            Check(!terminal.Contains(item.Sequence), "Received a prediction after the sequence ended.");
            counts[item.Sequence]++;
            if (item.Final) terminal.Add(item.Sequence);
        }
        Check(counts.SequenceEqual([2, 1, 1, 3]) && terminal.Count == 4, "Mixed termination boundaries.");
        int calls = inputs.Sum(row => (row.Length + 2) / 3) + counts.Sum();
        Check(peers.All(p => p.Released == inputs.Length && p.Active == 0 && p.Calls == calls),
            "A stage decoded past a terminal token or leaked a reservation.");
    }

    private static async Task VerifyEarlyStopAsync(CancellationToken ct)
    {
        var (pipeline, peers, _) = Open(2, 2, false, false);
        await using var release = pipeline;
        int started = 0;
        var inFlight = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var complete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool interrupted = false;
        peers[0].Before = async (request, token) =>
        {
            if (request.Op != DecoderOp.Decode || Interlocked.Increment(ref started) != 2) return;
            inFlight.TrySetResult();
            try { await complete.Task.WaitAsync(token); }
            finally { interrupted = token.IsCancellationRequested; }
        };
        peers[1].Before = (_, token) => inFlight.Task.WaitAsync(token);
        var reader = pipeline.GenerateBatchAsync([[1], [2]], 4, ct).GetAsyncEnumerator();
        Check(await reader.MoveNextAsync(), "Expected an initial prediction.");
        var stop = reader.DisposeAsync().AsTask();
        complete.TrySetResult();
        await stop;
        Check(!interrupted && peers.All(x => x.Active == 0 && !x.Busy), "The consumer broke an ordered frame.");
        Check((await ReadAsync(pipeline, [[11]], 2, ct)).Count == 1, "The stream could not be reused.");
    }

    private static async Task VerifyFailuresAsync(CancellationToken ct)
    {
        var (pipeline, peers, _) = Open(3, 3, false, false);
        await using var release = pipeline;
        foreach (int[][] invalid in new int[][][] { [], [[1], []], [[7], [-1]], [[2], [97]], [[4], new int[64]] })
            await ExpectAsync<ArgumentException>(() => ReadAsync(pipeline, invalid, 2, ct));
        await ExpectAsync<ArgumentOutOfRangeException>(() => ReadAsync(pipeline, [[3]], 0, ct));
        await ExpectAsync<ArgumentNullException>(() => ReadAsync(pipeline, null!, 1, ct));
        Check(peers.All(p => p.Calls == 0), "Invalid prompts reached a peer.");

        foreach (var fault in new[] { Fault.Length, Fault.Version, Fault.Score, Fault.Release })
        {
            var stage = fault == Fault.Score ? peers[^1] : peers[0];
            stage.FailOnce = fault;
            await ExpectAsync<InvalidDataException>(() => ReadAsync(pipeline, Inputs, 3, ct));
            Check(peers.All(p => p.Active == 0 && !p.Busy), "A failed batch retained state.");
            var next = await ReadAsync(pipeline, [[9]], 1, ct);
            Check(next is [{ Final: true }], "No recovery after a failed batch.");
        }

        // Hold one live decode until a different stage fails. Cleanup must drain the blocked RPC first.
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int first = 0;
        peers[0].Before = async (request, token) =>
        {
            if (request.Op == DecoderOp.Decode && Interlocked.Increment(ref first) == 2)
            {
                entered.TrySetResult();
                await Task.Delay(Timeout.Infinite, token);
            }
        };
        peers[1].Before = async (request, token) =>
        {
            if (request.Op != DecoderOp.Decode) return;
            await entered.Task.WaitAsync(token);
            throw new IOException("Peer interrupted.");
        };
        await ExpectAsync<IOException>(() => ReadAsync(pipeline, Inputs, 2, ct));
        Check(peers.All(p => p.Active == 0 && !p.Busy), "Cleanup raced with an active RPC.");
        foreach (var stage in peers) stage.Before = null;

        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await ExpectAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in pipeline.GenerateBatchAsync(Inputs, 4).WithCancellation(cancel.Token))
                cancel.Cancel();
        });
        Check(peers.All(p => p.Active == 0 && !p.Busy), "Cancellation retained a sequence.");
        Check((await ReadAsync(pipeline, [[9]], 1, ct)).Single().Final, "Slots leaked after cancellation.");
    }

    private static async Task VerifyPressureAsync(CancellationToken ct)
    {
        var (pipeline, peers, _) = Open(2, 2, true, false);
        await using var release = pipeline;
        var prompts = Enumerable.Repeat(new[] { 1, 2, 3 }, 10_000).ToArray();
        await using (var stream = pipeline.GenerateBatchAsync(prompts, 5, ct).GetAsyncEnumerator())
        {
            Check(await stream.MoveNextAsync() && !stream.Current.Final, "Expected a partial stream.");
            int issued = peers.Sum(x => x.Calls);
            await Task.Delay(15, ct);
            Check(peers.Sum(x => x.Calls) <= issued + peers.Length && peers.All(x => x.Released == 0 && x.Peak <= 2),
                "A paused reader did not apply backpressure.");
        }
        Check(peers.All(x => x.Active == 0 && !x.Busy), "Abandoned stream retained a cache.");
        await using (var first = pipeline.GenerateAsync([1, 2], 4, ct).GetAsyncEnumerator())
        {
            Check(await first.MoveNextAsync(), "Single generation did not start.");
            var second = await ReadAsync(pipeline, [[2], [9], [11]], 2, ct);
            Check(second.Count(x => x.Final) == 3 && peers.All(x => x.Active == 1 && x.Peak <= 2),
                "Batch exhausted the slots held by another stream.");
        }
        Check(peers.All(x => x.Active == 0), "Single generation leaked a slot.");
    }

    private static async Task<List<BatchToken>> ReadAsync(DecoderPipeline pipeline, int[][] ids, int maxTokens,
        CancellationToken ct)
    {
        var list = new List<BatchToken>();
        await foreach (var value in pipeline.GenerateBatchAsync(ids, maxTokens, ct)) list.Add(value);
        return list;
    }

    private static async Task ExpectAsync<T>(Func<Task> run) where T : Exception
    {
        try { await run(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }

    private static void Check(bool success, string reason)
    {
        if (!success) throw new InvalidOperationException(reason);
    }

    private static (DecoderPipeline Pipeline, Peer[] Peers, Overlap Probe) Open(int stages, int slots, bool tied, bool training)
    {
        var config = new DecoderConfig
        {
            ModelType = "llama", HiddenSize = 8, NumHiddenLayers = stages, IntermediateSize = 24,
            NumAttentionHeads = 2, NumKeyValueHeads = 1, MaxPositionEmbeddings = 64, VocabSize = 97,
            TieWordEmbeddings = tied, EosTokenId = JsonSerializer.SerializeToElement(new[] { 10, 12 })
        };
        var job = new Workload(64, 3, slots, AdapterRank: training ? 2 : 0, ReturnToEmbedding: tied);
        var probe = new Overlap();
        var peers = Enumerable.Range(0, stages).Select(i =>
            new Peer(new StageDefinition(config, job, new LayerRange(i, 1)), probe)).ToArray();
        return (new DecoderPipeline(peers), peers, probe);
    }

    private enum Fault { None, Length, Version, Score, Release }

    private sealed class Overlap
    {
        private int _active;
        public int Peak { get; private set; }
        public void Enter() { lock (this) Peak = Math.Max(Peak, ++_active); }
        public void Exit() { lock (this) --_active; }
    }

    private sealed class Peer(StageDefinition definition, Overlap overlap) : IDecoderStage
    {
        private readonly Dictionary<Guid, int> _positions = [];
        private int _busy;
        public StageDefinition Definition => definition;
        public Func<DecoderRequest, CancellationToken, Task>? Before { get; set; }
        public Fault FailOnce { get; set; }
        public int Active => _positions.Count;
        public int Peak { get; private set; }
        public int Released { get; private set; }
        public int Skipped { get; private set; }
        public int Calls { get; private set; }
        public bool Busy => Volatile.Read(ref _busy) != 0;

        public async ValueTask<DecoderReply> RunAsync(DecoderRequest r, CancellationToken ct)
        {
            Check(Interlocked.Exchange(ref _busy, 1) == 0, "Two concurrent requests reached the same peer.");
            overlap.Enter();
            try
            {
                Calls++;
                if (Before is { } hook) await hook(r, ct);
                if (r.Op == DecoderOp.Release)
                {
                    if (FailOnce == Fault.Release)
                    {
                        FailOnce = Fault.None;
                        throw new InvalidDataException("Release failed.");
                    }
                    if (_positions.Remove(r.Session)) Released++;
                    return new();
                }
                await Task.Yield();
                ct.ThrowIfCancellationRequested();
                if (r.Op == DecoderOp.Project)
                {
                    Check(definition.Projects && _positions[r.Session] == r.Position, "Projection without prefix.");
                    return Predict(r.Activations!);
                }
                Check(r.Op == DecoderOp.Decode && _positions.GetValueOrDefault(r.Session) == r.Position,
                    "Unexpected request or KV offset.");
                float[] hidden = definition.First
                    ? r.Tokens!.SelectMany(id => Enumerable.Repeat((float)id, 8)).ToArray()
                    : r.Activations!;
                _positions[r.Session] = r.Position + hidden.Length / 8;
                Peak = Math.Max(Peak, Active);
                if (FailOnce is Fault.Length or Fault.Version)
                {
                    var failure = FailOnce;
                    FailOnce = Fault.None;
                    return failure == Fault.Length ? new(Activations: []) : new(Version: 1, Activations: hidden);
                }
                if (r.SkipProjection)
                {
                    Check(definition.Last, "Unexpected skip flag.");
                    Skipped++;
                    return new();
                }
                if (!definition.Last) return new(Activations: hidden);
                return definition.Projects ? Predict(hidden) : new(Activations: hidden[^8..]);
            }
            finally
            {
                overlap.Exit();
                Volatile.Write(ref _busy, 0);
            }
        }

        private DecoderReply Predict(float[] hidden)
        {
            int id = ((int)hidden[^1] + 1) % 97;
            bool corrupt = FailOnce == Fault.Score;
            FailOnce = Fault.None;
            return new(TokenId: id, Score: corrupt ? float.NaN : id + .125f);
        }

        public bool FailDisposal { get; set; }
        public int DisposeCalls { get; private set; }
        public ValueTask DisposeAsync()
        {
            DisposeCalls++;
            return FailDisposal ? ValueTask.FromException(new IOException("Failed peer shutdown.")) : ValueTask.CompletedTask;
        }
    }
}
