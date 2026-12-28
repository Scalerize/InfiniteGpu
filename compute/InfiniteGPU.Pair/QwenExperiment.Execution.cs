using System.Diagnostics;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Transport;
using InfiniteGPU.Language.Transformer;

namespace InfiniteGPU.Pair;

internal static partial class QwenExperiment
{
    private const double LearningRate = 0.04;
    private sealed record Metrics(int Version, int Calls, int Positions, string? Prediction = null,
        string? Adapted = null, int[]? Tokens = null, double[]? TokenMs = null,
        double[]? Losses = null, double[]? TrainMs = null, LinkSample? Link = null);

    private sealed class Borrowed(DecoderStage local) : IDecoderStage
    {
        public StageDefinition Definition => local.Definition;
        public DecoderTrainingProfile TrainingProfile => local.TrainingProfile;
        public ValueTask<DecoderReply> RunAsync(DecoderRequest request, CancellationToken ct) => local.RunAsync(request, ct);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static async Task<Metrics> LeadAsync(DecoderStage native, StageDefinition second, DecoderTokenizer tokenizer,
        IMessageChannel link, CancellationToken ct)
    {
        var remote = new RemoteStage(second, link, FrameLimit);
        await using var pipeline = new DecoderPipeline([new Borrowed(native), remote]);
        var input = tokenizer.Encode(Prompt);
        var output = new List<int>();
        var latencies = new List<double>();
        var timer = Stopwatch.StartNew();
        await foreach (var token in pipeline.GenerateAsync(input, 3, ct))
        {
            latencies.Add(timer.Elapsed.TotalMilliseconds);
            output.Add(token.Id);
            Console.WriteLine($"Token {token.Id} : {tokenizer.Decode([token.Id])}  ({latencies[^1]:F1} ms)");
            timer.Restart();
        }
        var prediction = tokenizer.Decode(output);
        Console.WriteLine($"Inference : {Prompt} =>{prediction}");
        var sample = tokenizer.Encode(Prompt + " Paris");
        var losses = new double[Steps];
        var trainMs = new double[Steps];
        for (int i = 0; i < Steps; i++)
        {
            Console.WriteLine($"Debut de la mise a jour {i + 1}/{Steps}.");
            timer.Restart();
            var step = await pipeline.TrainStepAsync(sample, LearningRate, 1, ct);
            if (step.Version != i + 1 || !double.IsFinite(step.GradientNorm) || !double.IsFinite(step.Loss))
                throw new InvalidDataException("Invalid training step.");
            trainMs[i] = timer.Elapsed.TotalMilliseconds;
            losses[i] = step.Loss;
            Console.WriteLine($"Entrainement LoRA {step.Version}/{Steps}, perte {step.Loss:F6}, norme {step.GradientNorm:F6}, {trainMs[i]:F0} ms.");
        }
        var adapted = new List<int>();
        await foreach (var token in pipeline.GenerateAsync(input, 1, ct)) adapted.Add(token.Id);
        var text = tokenizer.Decode(adapted);
        Console.WriteLine($"Inference adaptee : {Prompt} =>{text}");
        var stats = remote.Statistics;
        return new(pipeline.Version, output.Count + 3 + 4 * Steps,
            input.Length * (2 + Steps) + output.Count - 1, prediction, text,
            output.ToArray(), latencies.ToArray(), losses, trainMs, stats);
    }

    private static async Task<Metrics> ServeAsync(DecoderStage stage, IMessageChannel channel, CancellationToken ct)
    {
        int calls = 0, positions = 0, version = 0;
        bool adapted = false;
        int width = stage.Definition.Config.HiddenSize;
        while (true)
        {
            var frame = await channel.ReceiveAsync(FrameLimit, ct);
            if (frame.Kind == MessageKind.Finish) break;
            frame.Ensure(MessageKind.Execute);
            var request = DecoderCodec.ReadRequest(frame.Body, FrameLimit);
            if (++calls > 32 || request.Session == Guid.Empty || request.Checkpoint != null ||
                request.SequenceLengths != null || request.SkipProjection ||
                request.Position is < 0 or > 16 || request.Version is < 0 or > Steps ||
                request.Op is not (DecoderOp.Decode or DecoderOp.Release or DecoderOp.Forward or DecoderOp.Loss or
                    DecoderOp.Prepare or DecoderOp.Commit or DecoderOp.Abort) ||
                request.Op == DecoderOp.Commit && (version >= Steps || !double.IsFinite(request.StepSize) ||
                    request.StepSize is <= 0 or > LearningRate) ||
                (request.Op == DecoderOp.Loss ? request.Tokens == null || !request.Tokens.AsSpan().SequenceEqual(Targets)
                    : request.Tokens != null))
                throw new InvalidDataException("Operation outside the fixed test.");
            if (request.Op is DecoderOp.Forward or DecoderOp.Decode)
            {
                if (request.Activations is not { } data || data.Length != (request.Position == 0 ? 5 : 1) * width ||
                    (positions += data.Length / width) > 27)
                    throw new InvalidDataException("Invalid feature count.");
                if (request.Op == DecoderOp.Decode && version == Steps) adapted = true;
            }
            else if (request.Activations != null) throw new InvalidDataException("Unexpected remote data.");
            if (request.Op == DecoderOp.Loss) Console.WriteLine($"Calcul des gradients {version + 1}/{Steps}...");
            long start = Stopwatch.GetTimestamp();
            var reply = await stage.RunAsync(request, ct);
            float workMs = (float)Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            if (request.Op is DecoderOp.Decode or DecoderOp.Forward or DecoderOp.Loss)
                Console.WriteLine($"{request.Op} : {workMs:F1} ms.");
            if (request.Op == DecoderOp.Commit)
            {
                version = reply.Version;
                Console.WriteLine($"Entrainement synchronise {version}/{Steps}.");
            }
            await DecoderCodec.SendReplyAsync(channel, reply, workMs, true, ct);
        }
        if (!adapted || version != Steps) throw new InvalidDataException("Incomplete test.");
        return new(version, calls, positions);
    }
}
