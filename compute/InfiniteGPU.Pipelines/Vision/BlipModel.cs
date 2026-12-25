using InfiniteGPU.Pipelines.Runtime;
using InfiniteGPU.Pipelines.Text;
using TorchSharp;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Vision;

internal sealed record BlipConfiguration(ClipTower VisionConfig, BlipLanguage TextConfig, string[] Architectures);
internal sealed record BlipLanguage(int HiddenSize, int NumHiddenLayers, int NumAttentionHeads, int MaxPositionEmbeddings,
    int BosTokenId, int SepTokenId, double LayerNormEps = 1e-12, string HiddenAct = "gelu");

/// <summary>BLIP image captioning and visual QA. Split the vision and question encoders in forward order.</summary>
internal sealed class BlipModel(StageContext stage, BlipConfiguration config)
{
    private readonly ModelWeights _weights = stage.Weights;
    private readonly BlipLanguage _language = config.TextConfig;

    internal PipelineReply Run()
    {
        bool qa = config.Architectures.Contains("BlipForQuestionAnswering");
        if (qa != (stage.Task == "visual-question-answering")) throw new NotSupportedException("BLIP head mismatch.");
        var vision = config.VisionConfig;
        int bridge = vision.NumHiddenLayers + 1;
        using var tokenizer = stage.Runs(bridge) || stage.Last ? new CheckpointTokenizer(stage.Model, stage.Directory) : null;
        using var source = stage.First ? null : new ActivationStream(stage, false);
        using var sink = stage.Last ? null : new ActivationStream(stage, true);
        var blocks = new ClipBlocks(_weights);
        var prior = source?.Read(stage.Start > bridge ? 2 : 1);
        source?.ExpectEnd();
        var image = prior?[0] ?? blocks.Patches(new ImageProcessor(stage).Load(vision.ImageSize), "vision_model.", vision);
        int side = vision.ImageSize / vision.PatchSize;
        if (!image.shape.AsSpan().SequenceEqual([1L, checked(side * side + 1), vision.HiddenSize]))
            throw new InvalidDataException("Invalid BLIP image shape.");
        for (int i = 0; i < vision.NumHiddenLayers; i++)
        {
            if (!stage.Runs(i + 1)) continue;
            stage.Cancellation.ThrowIfCancellationRequested();
            var next = blocks.Layer(image, $"vision_model.encoder.layers.{i}", vision);
            image.Dispose();
            image = next;
        }
        if (stage.End <= bridge)
        {
            sink!.Write(image);
            return new(Format: "igpa");
        }
        if (stage.Runs(bridge)) image = _weights.Norm(image, "vision_model.post_layernorm", vision.LayerNormEps);
        if (!qa)
        {
            long[] prompt = stage.Parameters.Inputs.TryGetValue("prompt", out var value)
                ? tokenizer!.Ids(value.GetString()!) : [];
            return Decode(tokenizer!, image, [_language.BosTokenId, .. prompt], prompt.Length, false);
        }

        Tensor text;
        if (stage.Runs(bridge))
        {
            var ids = tokenizer!.Ids(stage.Text("question"), true);
            if (ids.Length > Math.Min(stage.Limits.MaxQuestionTokens, _language.MaxPositionEmbeddings))
                throw new InvalidDataException("Question exceeds BLIP context.");
            text = Embed("text_encoder.", ids, 0);
        }
        else text = prior![1];
        if (text.ndim != 3 || text.size(0) != 1 || text.size(1) < 1 ||
            text.size(1) > _language.MaxPositionEmbeddings || text.size(2) != _language.HiddenSize)
            throw new InvalidDataException("Invalid BLIP question shape.");
        for (int i = 0; i < _language.NumHiddenLayers; i++)
        {
            if (!stage.Runs(bridge + 1 + i)) continue;
            stage.Cancellation.ThrowIfCancellationRequested();
            var next = Layer(text, image, "text_encoder.", i, null, 0);
            text.Dispose();
            text = next;
        }
        if (sink != null)
        {
            sink.Write(image, text);
            return new(Format: "igpa");
        }
        return Decode(tokenizer!, text, [_language.BosTokenId], checked((int)text.size(1)), true);
    }

    private Tensor Embed(string root, long[] ids, int start)
    {
        using var scope = NewDisposeScope();
        var word = _weights.Lookup(root + "embeddings.word_embeddings", ids);
        _weights.AddPositionsInPlace(word, root + "embeddings.position_embeddings.weight", start);
        return _weights.Norm(word.unsqueeze(0), root + "embeddings.LayerNorm", _language.LayerNormEps)
            .MoveToOuterDisposeScope();
    }

    private Tensor Layer(Tensor x, Tensor context, string root, int layer, DecoderMemory? memory, int offset)
    {
        using var scope = NewDisposeScope();
        string path = root + $"encoder.layer.{layer}.";
        x = Attend(x, x, path + "attention.", false);
        x = Attend(x, context, path + "crossattention.", true);
        var hidden = Neural.Activate(_weights.Linear(x, path + "intermediate.dense"), _language.HiddenAct);
        return _weights.Norm(x + _weights.Linear(hidden, path + "output.dense"), path + "output.LayerNorm",
            _language.LayerNormEps).MoveToOuterDisposeScope();

        Tensor Attend(Tensor input, Tensor states, string prefix, bool cross)
        {
            Tensor Key() => _weights.Linear(states, prefix + "self.key");
            Tensor Value() => _weights.Linear(states, prefix + "self.value");
            var q = _weights.Linear(input, prefix + "self.query");
            var (key, value) = memory == null ? (Key(), Value()) : cross ? memory.Static(layer, Key, Value)
                : memory.Append(layer, offset, Key(), Value());
            var attended = Neural.Attention(q, key, value, _language.NumAttentionHeads,
                causal: memory != null && !cross && input.size(1) > 1);
            return _weights.Norm(input + _weights.Linear(attended, prefix + "output.dense"),
                prefix + "output.LayerNorm", _language.LayerNormEps);
        }
    }

    private PipelineReply Decode(CheckpointTokenizer tokenizer, Tensor states, long[] prefix, int count, bool qa)
    {
        const string root = "text_decoder.bert.";
        const string head = "text_decoder.cls.predictions.";
        int limit = Math.Min(stage.Parameters.Pipeline.MaxNewTokens, _language.MaxPositionEmbeddings - prefix.Length + 1);
        if (limit <= 0) throw new InvalidDataException("BLIP prompt exceeds decoder context.");
        using var memory = new DecoderMemory(_language.NumHiddenLayers, prefix.Length + limit - 1);
        var generated = new List<long>();
        int position = 0;
        for (int step = 0; step < limit; step++)
        {
            stage.Cancellation.ThrowIfCancellationRequested();
            using var scope = NewDisposeScope();
            var x = Embed(root, prefix, position);
            for (int i = 0; i < _language.NumHiddenLayers; i++)
            {
                var next = Layer(x, states, root, i, memory, position);
                x.Dispose();
                x = next;
            }
            position += prefix.Length;
            x = Neural.Activate(_weights.Linear(x.select(1, -1), head + "transform.dense"), _language.HiddenAct);
            x = _weights.Norm(x, head + "transform.LayerNorm", _language.LayerNormEps);
            string weight = _weights.Has(head + "decoder.weight") ? head + "decoder" : root + "embeddings.word_embeddings";
            var logits = _weights.Project(x, weight, _weights.Optional(head + "bias") ?? _weights.Optional(head + "decoder.bias"));
            long token = logits.argmax(-1).item<long>();
            generated.Add(token);
            if (token == _language.SepTokenId) break;
            prefix = [token];
        }
        var answer = tokenizer.Decode(generated).Trim();
        return qa ? PipelineReply.Data(new GeneratedAnswer(answer), count, generated.Count) :
            new(Text: answer, InputUnits: count, OutputUnits: generated.Count);
    }
}
