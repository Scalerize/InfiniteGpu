using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Language.Transformer;
using InfiniteGPU.Pipelines.Runtime;
using InfiniteGPU.Pipelines.Speech;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Text;

/// <summary>Runs a path chosen from the inspected towers. The stage may start or end at a media,
/// projection, prompt, causal layer or codec boundary. It only opens the tensors on its interval.</summary>
internal sealed partial class HybridInference(StageContext stage, HybridPipeline path)
{
    internal sealed record Config(HybridModel Hybrid);

    private HybridModel Model => path.Model;
    private HybridTextGeometry Text => Model.Text;
    private CancellationToken Cancellation => stage.Cancellation;
    private int Limit => stage.Parameters.Pipeline.MaxNewTokens;

    internal PipelineReply Run()
    {
        if (stage.Start < 0 || stage.Start >= path.Blocks || stage.End <= stage.Start ||
            !stage.Last && stage.End >= path.Blocks || stage.Last && stage.End != int.MaxValue && stage.End != path.Blocks)
            throw new InvalidDataException("Invalid hybrid layer interval.");
        if (path.Speaking && stage.Start > path.Projection) return DecodeSpeech(Read());
        using var tokenizer = path.Tokenizer(new(stage.Start, Math.Min(path.Blocks, stage.End) - stage.Start))
            ? new CheckpointTokenizer(stage.Model, stage.Directory) : null;
        Tensor x;
        if (stage.Start <= path.Bridge)
        {
            using var media = new MediaSequence(Model.Text.Geometry.Width, Model.Text.Geometry.Positions);
            if (path.Visual) EncodeVision(media);
            if (path.Listening) EncodeAudio(media);
            if (!stage.Runs(path.Bridge)) return new(Format: "igpa");
            x = Embed(tokenizer!, media);
        }
        else x = Read();
        Check(x, Text.Geometry.Width, Text.Geometry.Positions);
        var stack = new HybridStack(stage.Weights, Text.Prefix, Text.Geometry);
        if (path.Feedback) return Generate(stack, x, tokenizer!);

        int start = Math.Max(0, stage.Start - path.Bridge - 1);
        int end = Math.Min(Text.Geometry.Layers, stage.End - path.Bridge - 1);
        if (start < end)
            x = stack.TransformCausal(x, new(start, end - start), stage.Limits.PrefillChunkTokens, Cancellation);
        if (!stage.Runs(path.Projection)) return Send(x);
        var hidden = stack.FinalNorm(x.narrow(0, x.size(0) - 1, 1));
        int token = Next(hidden);
        var limits = Configuration.ReadOrDefault<DenseGenerator.EndTokens>(stage.Model, "generation_config.json");
        return new(Text: IsEnd(token, limits) ? "" : tokenizer!.Decode([token]).Trim(),
            InputUnits: checked((int)x.size(0)), OutputUnits: 1);
    }

    private PipelineReply Generate(HybridStack stack, Tensor prompt, CheckpointTokenizer tokenizer)
    {
        using var scope = NewDisposeScope();
        int length = checked((int)prompt.size(0));
        int available = Text.Geometry.Positions - length + 1;
        if (available < Limit) throw new InvalidDataException("Prompt and requested output exceed the model context.");
        var layers = new LayerRange(0, Text.Geometry.Layers);
        using var state = new HybridState(Text.Geometry, layers, checked(length + Limit - 1));
        var end = path.Speaking ? null : Configuration.ReadOrDefault<DenseGenerator.EndTokens>(stage.Model, "generation_config.json");
        var symbols = new List<long>();
        var frames = new List<int[]>();
        var speech = path.Speaking ? new HybridCodeGenerator(stage, Model.Codes!, new Random(0), Model.Prefix) : null;
        int used = 0;
        while (used < Limit)
        {
            Cancellation.ThrowIfCancellationRequested();
            using var step = NewDisposeScope();
            int first = state.Length;
            Tensor rows;
            if (first < length)
                rows = prompt.narrow(0, first, Math.Min(stage.Limits.PrefillChunkTokens, length - first));
            else if (speech != null) rows = speech.Embed(frames[^1]);
            else rows = stage.Weights.Lookup(Text.Tokens[..^7], symbols[^1]);
            var output = stack.Transform(rows, layers, first, state, Cancellation);
            if (state.Length < length) continue;
            var hidden = stack.FinalNorm(output.narrow(0, output.size(0) - 1, 1));
            used++;
            if (speech != null)
            {
                var codes = speech.Predict(hidden, frames);
                if (codes.Contains(Model.Codes!.Eos)) break;
                if (frames.Count >= FrameLimit()) throw new InvalidDataException("Speech output exceeds the server policy.");
                frames.Add(codes);
            }
            else
            {
                int token = Next(hidden);
                if (IsEnd(token, end!)) break;
                symbols.Add(token);
            }
        }
        if (speech == null) return new(Text: tokenizer.Decode(symbols).Trim(), InputUnits: length, OutputUnits: used);
        if (frames.Count == 0) throw new InvalidDataException("The selected model returned no speech frames.");
        var packed = tensor(frames.SelectMany(x => x).ToArray()).view(frames.Count, Model.Codes!.Codebooks);
        return stage.End <= path.Projection + 1 ? Send(packed) : DecodeSpeech(packed);
    }

    private bool IsEnd(int token, DenseGenerator.EndTokens limits) => token == Model.Eos || limits.IsEnd(token);

    private int Next(Tensor hidden)
    {
        using var scope = NewDisposeScope();
        var scores = stage.Weights.Linear(hidden, Text.Head[..^7]);
        MediaTextScores.Apply(scores, Text, path.Visual || path.Listening);
        var (maximum, best) = scores.view(-1).max(0);
        if (!float.IsFinite(maximum.item<float>())) throw new ArithmeticException("Invalid language model score.");
        return checked((int)best.item<long>());
    }

    private Tensor Read()
    {
        using var stream = new ActivationStream(stage, false);
        var x = stream.Read(1)[0];
        stream.ExpectEnd();
        return x;
    }

    private PipelineReply Send(Tensor value)
    {
        if (stage.Last) throw new InvalidDataException("Missing the final operator.");
        using var stream = new ActivationStream(stage, true);
        stream.Write(value);
        return new(Format: "igpa");
    }

    private static void Check(Tensor x, int width, int positions) => MediaSequence.Check(x, width, positions);
}
