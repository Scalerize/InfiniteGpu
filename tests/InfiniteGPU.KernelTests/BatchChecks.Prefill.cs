using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.KernelTests;

internal static partial class BatchChecks
{
    private static async Task VerifyOrderedPrefillAsync(CancellationToken ct)
    {
        foreach (int total in new[] { 2, 3, 4, 8, 64, 256 })
        {
            var (pipeline, peers, probe) = Open(total, 1, total % 3 != 0, false);
            await using var release = pipeline;
            int window = Math.Min(4, total);
            var definition = peers[0].Definition;
            var shape = definition.Config.Shape;
            var job = definition.Workload;
            var reserved = DecoderPipeline.PrefillBufferBytes(shape, job, total);
            Check(reserved == (window - 1) * ((128L << 10) + 4L * 3 * 8 * sizeof(float)), "Incorrect reservation.");
            Check(DecoderPipeline.PrefillBufferBytes(shape, job, 1) == 0 &&
                  DecoderPipeline.PrefillBufferBytes(shape, job with { ChunkTokens = 64 }, total) == 0 &&
                  DecoderPipeline.PrefillBufferBytes(shape with { Width = 131072 },
                      job with { ChunkTokens = 16 }, total) == 0, "A serial prompt reserved extra bytes.");
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var finalArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var unblock = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int launched = 0, retired = 0, peak = 0;
            peers[0].Before = (request, _) =>
            {
                if (request.Op == DecoderOp.Decode)
                {
                    int sent = Interlocked.Increment(ref launched);
                    int active = sent - Volatile.Read(ref retired);
                    if (sent == window) started.TrySetResult();
                    peak = Math.Max(peak, active);
                    Check(active <= window, "Exceeded the prefill window.");
                }
                return Task.CompletedTask;
            };
            peers[^1].Before = async (request, token) =>
            {
                if (request.Op != DecoderOp.Decode) return;
                if (request.Position == 0)
                {
                    finalArrived.TrySetResult();
                    await unblock.Task.WaitAsync(token);
                }
                Interlocked.Increment(ref retired);
            };
            int[] prompt = new int[61];
            prompt[^1] = 8;
            var run = ReadAsync(pipeline, [prompt], 3, ct);
            await Task.WhenAll(started.Task, finalArrived.Task).WaitAsync(ct);
            Check(launched == window && retired == 0, "The last-stage gate did not bound prefill.");
            unblock.TrySetResult();
            var predictions = await run;
            Check(predictions is [{ Token.Id: 9, Position: 0, Final: false }, { Token.Id: 10, Position: 1, Final: true }],
                "Unexpected tokens from an overlapped prompt.");
            Check(peers.All(p => p.Active == 0 && !p.Busy && p.Peak == 1 && p.Released == 1) &&
                  peers[^1].Skipped == 20 && peak == window && launched == retired && launched == 22,
                "Invalid ordered prefill or a leaked KV cache.");
            Check(probe.Peak <= total, "More than one request reached a single peer.");
        }

        foreach (bool cancel in new[] { false, true })
        {
            var (pipeline, peers, _) = Open(4, 1, true, false);
            await using var release = pipeline;
            using var interrupted = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            bool drained = false;
            peers[0].Before = async (request, token) =>
            {
                if (request.Op == DecoderOp.Decode && request.Position == 3)
                {
                    using var failedCallback = cancel ? default : token.Register(static () =>
                        throw new InvalidOperationException("Failure while cancelling the transport."));
                    secondStarted.TrySetResult();
                    try { await Task.Delay(Timeout.Infinite, token); }
                    finally { drained = true; }
                }
            };
            peers[1].Before = async (request, token) =>
            {
                if (request.Op != DecoderOp.Decode) return;
                await secondStarted.Task.WaitAsync(token);
                if (cancel) interrupted.Cancel();
                else throw new IOException("Synthetic prefill failure.");
            };
            peers[2].Before = (request, _) =>
            {
                if (request.Op == DecoderOp.Release) Check(drained, "Released KV before draining in-flight work.");
                return Task.CompletedTask;
            };
            async Task Run()
            {
                await foreach (var _ in pipeline.GenerateAsync(new int[61], 1, interrupted.Token))
                    throw new InvalidOperationException("An interrupted prefill produced a token.");
            }
            if (cancel) await ExpectAsync<OperationCanceledException>(Run);
            else await ExpectAsync<IOException>(Run);
            Check(drained && peers.All(p => p.Active == 0 && !p.Busy), "In-flight prefill survived cancellation.");
            foreach (var peer in peers) peer.Before = null;
            var result = await ReadAsync(pipeline, [new int[61]], 1, ct);
            Check(result is [{ Token.Id: 1, Final: true }] && peers.All(p => p.Active == 0),
                "A failed prefill prevented recovery.");
        }
        await VerifySharedPipelineAsync(ct);
        var (failedDisposal, targets, _) = Open(4, 1, false, false);
        targets[0].FailDisposal = targets[2].FailDisposal = true;
        try
        {
            await failedDisposal.DisposeAsync();
            throw new InvalidOperationException("Failed stage disposal went unnoticed.");
        }
        catch (AggregateException ex) when (ex.InnerExceptions.Count == 2) { }
        await failedDisposal.DisposeAsync();
        Check(targets.All(p => p.DisposeCalls == 1), "A failed disposal prevented release of another stage.");
        Console.WriteLine("PASS single-session prefill, bounded credit, 2/3/4/8/64/256 ordered stages, late failure and cancellation.");
    }

    private static async Task VerifySharedPipelineAsync(CancellationToken ct)
    {
        var (pipeline, peers, _) = Open(3, 2, true, false);
        await using var release = pipeline;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var proceed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int started = 0;
        peers[0].Before = async (request, token) =>
        {
            if (request.Op != DecoderOp.Decode || Interlocked.Increment(ref started) != 1) return;
            entered.TrySetResult();
            await proceed.Task.WaitAsync(token);
        };
        var first = ReadAsync(pipeline, [new int[61]], 3, ct);
        await entered.Task.WaitAsync(ct);
        var second = ReadAsync(pipeline, [[11]], 2, ct);
        // The second caller has its own sequence slot but cannot issue an overlapping RPC
        // on the first stage. A third consumer must wait for one of the two session slots.
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var third = ReadAsync(pipeline, [[9]], 1, waiting.Token);
        waiting.Cancel();
        await ExpectAsync<OperationCanceledException>(() => third);
        proceed.TrySetResult();
        var results = await Task.WhenAll(first, second);
        Check(results[0][^1] is { Final: true, Token.Id: 3 } && results[1] is [{ Final: true, Token.Id: 12 }] &&
              peers.All(p => p.Active == 0 && !p.Busy && p.Released == 2 && p.Peak <= 2),
            "Concurrent callers overlapped requests or exhausted the shared slots.");
    }
}
