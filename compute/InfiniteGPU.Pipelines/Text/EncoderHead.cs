using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Text;

internal sealed class EncoderHead(StageContext stage, EncoderConfiguration config, CheckpointTokenizer tokenizer,
    EncoderInputs inputs, string root)
{
    private readonly ModelWeights _weights = stage.Weights;
    private readonly Dictionary<int, (float[] Sum, long Weight)> _rows = [];
    private readonly List<TokenEntity> _detections = [];
    private readonly List<MaskPrediction[]> _predictions = [];
    private (float Score, string Answer, int Start, int End)? _best;

    internal void Add(EncoderWindow row, Tensor hidden)
    {
        switch (stage.Task)
        {
            case "feature-extraction":
            case "sentence-similarity":
                var representation = config.PairScore ? Classify(hidden).sigmoid() : config.SentencePooling switch
                {
                    "cls" => hidden.select(1, 0),
                    "last" => hidden.select(1, hidden.size(1) - 1),
                    "mean" => hidden.mean([1]),
                    _ => throw new NotSupportedException("Unsupported sentence pooling.")
                };
                Aggregate(row.Row, Neural.Floats(representation), row.Count);
                break;
            case "question-answering":
            case "document-question-answering":
                Extract(row, hidden);
                break;
            case "fill-mask":
                FillMasks(row, hidden);
                break;
            case "token-classification":
                Entities(row, hidden);
                break;
            case "text-classification":
            case "zero-shot-classification":
                AddLogits(row, Classify(hidden));
                break;
            default: throw new NotSupportedException("Unsupported encoder head.");
        }
    }

    internal void AddLogits(EncoderWindow row, Tensor logits) =>
        Aggregate(row.Row, Neural.Floats(logits), row.Count);

    private void Aggregate(int row, float[] value, int weight)
    {
        if (!_rows.TryGetValue(row, out var aggregate)) aggregate = (new float[value.Length], 0);
        for (int i = 0; i < value.Length; i++) aggregate.Sum[i] += value[i] * weight;
        _rows[row] = (aggregate.Sum, checked(aggregate.Weight + weight));
    }

    private Tensor Mean(int row)
    {
        var (sum, n) = _rows[row];
        return tensor(sum).div_(n);
    }

    private Tensor Classify(Tensor hidden)
    {
        var first = hidden.select(1, 0);
        if (_weights.Has("classifier.dense.weight"))
        {
            var pooled = _weights.Linear(first, "classifier.dense");
            pooled = config.ModelType == "electra" ? Neural.Activate(pooled, config.HiddenAct) : pooled.tanh();
            return _weights.Linear(pooled, "classifier.out_proj");
        }
        if (_weights.Has(root + "pooler.dense.weight")) first = _weights.Linear(first, root + "pooler.dense").tanh();
        if (_weights.Has("pre_classifier.weight")) first = _weights.Linear(first, "pre_classifier").relu();
        return _weights.Linear(first, "classifier");
    }

    private void Extract(EncoderWindow row, Tensor hidden)
    {
        var logits = Neural.Floats(_weights.Linear(hidden.narrow(1, row.Content, row.Count), "qa_outputs"));
        if (logits.Length != 2 * row.Count) throw new InvalidDataException("Expected start and end logits.");
        float maximum = float.NegativeInfinity;
        int position = 0;
        for (int i = 0; i < row.Count; i++)
        {
            if (logits[2 * i] > maximum)
            {
                maximum = logits[2 * i];
                position = i;
            }
            float score = maximum + logits[2 * i + 1];
            if (_best.HasValue && score <= _best.Value.Score) continue;
            if (row.Words is { } words)
            {
                int left = words[position], right = words[i];
                _best = (score, string.Join(" ", inputs.Document[left..(right + 1)]), left, right);
            }
            else
            {
                int left = row.Spans![position].Start, right = row.Spans[i].End;
                _best = (score, inputs.Context![left..right], left, right);
            }
        }
    }

    private void Entities(EncoderWindow row, Tensor hidden)
    {
        var scores = _weights.Linear(hidden.narrow(1, row.Content, row.Count), "classifier").softmax(-1);
        var labels = scores.argmax(-1).flatten().data<long>().ToArray();
        var probabilities = Neural.Floats(scores.gather(-1, tensor(labels).view(1, -1, 1)));
        for (int i = 0; i < labels.Length; i++)
        {
            string entity = config.Label((int)labels[i]);
            if (entity == "O") continue;
            var span = row.Spans![i];
            _detections.Add(new(entity, probabilities[i], stage.Text("text")[span.Start..span.End], span.Start, span.End));
        }
    }

    private void FillMasks(EncoderWindow row, Tensor hidden)
    {
        var ids = tokenizer.Ids(config.Roberta ? "<mask>" : "[MASK]");
        if (ids.Length != 1) throw new InvalidDataException("Tokenizer lacks a unique mask token.");
        for (int i = 0; i < row.Ids.Length; i++)
        {
            if (row.Ids[i] != ids[0]) continue;
            using var scope = NewDisposeScope();
            bool roberta = _weights.Has("lm_head.dense.weight");
            bool distil = _weights.Has("vocab_transform.weight");
            string dense = roberta ? "lm_head.dense" : distil ? "vocab_transform" : "cls.predictions.transform.dense";
            string norm = roberta ? "lm_head.layer_norm" : distil ? "vocab_layer_norm" : "cls.predictions.transform.LayerNorm";
            var x = Neural.Activate(_weights.Linear(hidden.select(1, i), dense), config.HiddenAct);
            x = _weights.Norm(x, norm, config.LayerNormEps);
            string decoder = roberta ? "lm_head.decoder" : distil ? "vocab_projector" : "cls.predictions.decoder";
            if (!_weights.Has(decoder + ".weight")) decoder = root + "embeddings.word_embeddings";
            var bias = _weights.Optional(roberta ? "lm_head.bias" : distil ? "vocab_projector.bias" : "cls.predictions.bias");
            var scores = _weights.Project(x, decoder, bias).softmax(-1).flatten();
            var (values, indices) = scores.topk((int)Math.Min(5, scores.numel()), 0);
            var probabilities = Neural.Floats(values);
            _predictions.Add(indices.data<long>().ToArray().Select((token, index) =>
            {
                var replacement = (long[])row.Ids.Clone();
                replacement[i] = token;
                return new MaskPrediction(probabilities[index], token, tokenizer.Decode([token]), tokenizer.Decode(replacement));
            }).ToArray());
        }
    }

    internal PipelineReply Result()
    {
        switch (stage.Task)
        {
            case "feature-extraction": return PipelineReply.Data(Neural.Floats(Neural.Unit(Mean(0))));
            case "sentence-similarity" when config.PairScore:
                return PipelineReply.Data(new Similarity(Mean(0).item<float>()));
            case "sentence-similarity":
                var score = (Neural.Unit(Mean(0)) * Neural.Unit(Mean(1))).sum().item<float>();
                return PipelineReply.Data(new Similarity(Math.Clamp(score, -1, 1)));
            case "question-answering":
            case "document-question-answering":
                var best = _best ?? throw new InvalidDataException("No valid answer span.");
                return PipelineReply.Data(new AnswerSpan(best.Answer, best.Start, best.End));
            case "token-classification": return PipelineReply.Data(_detections);
            case "fill-mask":
                if (_predictions.Count == 0) throw new InvalidDataException("Include the model's mask token.");
                return _predictions.Count == 1 ? PipelineReply.Data(_predictions[0]) : PipelineReply.Data(_predictions);
            case "text-classification":
                var logits = Mean(0);
                var probabilities = Neural.Floats(config.ProblemType == "regression" ? logits :
                    logits.numel() == 1 || config.ProblemType == "multi_label_classification" ? logits.sigmoid() : logits.softmax(-1));
                return Classification.Rank(probabilities, config.Label, 1);
            case "zero-shot-classification":
                int entailment = LabelId("entail");
                int contradiction = LabelId("contradict");
                var scores = new float[inputs.Labels.Length];
                for (int i = 0; i < scores.Length; i++)
                {
                    var row = Neural.Floats(Mean(i));
                    int id = entailment < 0 ? row.Length - 1 : entailment;
                    scores[i] = row[id];
                    if (scores.Length == 1)
                    {
                        int negative = contradiction >= 0 ? contradiction : id == 0 ? row.Length - 1 : 0;
                        scores[i] = 1 / (1 + MathF.Exp(row[negative] - scores[i]));
                    }
                }
                if (scores.Length > 1) scores = Neural.Floats(tensor(scores).softmax(-1));
                var order = Enumerable.Range(0, scores.Length).OrderByDescending(i => scores[i]).ToArray();
                return PipelineReply.Data(new LabelDistribution(stage.Text("text"),
                    order.Select(i => inputs.Labels[i]).ToArray(), order.Select(i => scores[i]).ToArray()));
            default: throw new NotSupportedException("Unsupported encoder task.");
        }
    }

    private int LabelId(string prefix)
    {
        if (config.Labels != null)
            foreach (var (id, name) in config.Labels)
                if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return id;
        return -1;
    }
}
