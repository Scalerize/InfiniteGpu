using System.Text;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;

namespace InfiniteGPU.Pipelines.Text;

internal readonly record struct TokenSpan(int Start, int End);
internal sealed record EncoderWindow(int Row, long[] Ids, long[] Types, int Content, int Count,
    int[]? Words = null, long[][]? Boxes = null, TokenSpan[]? Spans = null);

/// <summary>Partition-independent input windows. Positions, special tokens and source offsets stay aligned.</summary>
internal sealed class EncoderInputs(StageContext stage, EncoderConfiguration config, CheckpointTokenizer tokenizer)
{
    internal string[] Labels { get; private set; } = [];
    internal string[] Document { get; private set; } = [];
    internal string? Context { get; private set; }

    internal IEnumerable<EncoderWindow> Read()
    {
        int positions = checked(config.MaxPositionEmbeddings - config.Start);
        bool document = stage.Task == "document-question-answering";
        bool qa = stage.Task is "question-answering" or "document-question-answering";
        int limit = Math.Min(positions, document ? stage.Limits.MaxDocumentTokens : qa ?
            stage.Limits.MaxQuestionTokens : stage.Limits.MaxEmbeddingTokens);
        var specials = tokenizer.Ids("", true);
        if (specials.Length is not (1 or 2) || specials.Length == 1 && (qa || config.ModelType != SequenceClassifierGeometry.Implementation))
            throw new NotSupportedException("Expected a sequence separator.");
        var start = specials[..^1];
        var end = specials[^1];
        long[] separators = tokenizer.Encode("", true, "").Ids.Count == specials.Length + 2 ? [end, end] : [end];
        var text = qa ? stage.Text("question") : stage.Text("text");
        if (qa)
        {
            long[] question = tokenizer.Ids(text);
            long[] prefix = [.. start, .. question, .. separators];
            int room = limit - prefix.Length - 1;
            if (room < 1) throw new InvalidDataException("Question exceeds encoder positions.");
            long[] content;
            int[]? words = null;
            long[][]? boxes = null;
            TokenSpan[]? spans = null;
            if (document)
            {
                var entries = stage.Parameters.Inputs["word_boxes"].EnumerateArray().ToArray();
                Document = entries.Select(e => e[0].GetString()!).ToArray();
                boxes = entries.Select(e => e[1].EnumerateArray().Select(c => c.GetInt64()).ToArray()).ToArray();
                if (entries.Length > stage.Limits.MaxWordBoxes || boxes.Any(b => b.Length != 4 ||
                    b[2] < b[0] || b[3] < b[1] || b.Any(v => v is < 0 or > 1000)))
                    throw new InvalidDataException("Invalid document layout.");
                var ids = new List<long>();
                var index = new List<int>();
                for (int i = 0; i < entries.Length; i++)
                {
                    var pieces = tokenizer.Ids((separators.Length == 2 ? " " : "") + Document[i]);
                    ids.AddRange(pieces);
                    index.AddRange(Enumerable.Repeat(i, pieces.Length));
                }
                words = index.ToArray();
                content = ids.ToArray();
            }
            else
            {
                Context = stage.Text("context");
                (content, spans) = WithSpans(Context);
            }
            for (int first = 0, index = 0; first < content.Length; index++)
            {
                stage.Cancellation.ThrowIfCancellationRequested();
                if (document && index >= stage.Limits.MaxDocumentWindows)
                    throw new InvalidDataException("Document exceeds MaxDocumentWindows.");
                int take = Math.Min(room, content.Length - first);
                long[] ids = [.. prefix, .. content.AsSpan(first, take), end];
                var types = new long[ids.Length];
                if (config.TypeVocabSize > 1) Array.Fill(types, 1L, prefix.Length, take + 1);
                long[][]? positions2D = null;
                if (boxes != null && words != null)
                {
                    positions2D = new long[ids.Length][];
                    for (int i = 0; i < ids.Length; i++)
                        positions2D[i] = i >= prefix.Length && i < ids.Length - 1 ?
                            boxes[words[first + i - prefix.Length]] : ids[i] == end ? [1000, 1000, 1000, 1000] : [0, 0, 0, 0];
                }
                yield return new(0, ids, types, prefix.Length, take, words?[first..(first + take)],
                    positions2D, spans?[first..(first + take)]);
                if (first + take == content.Length) break;
                first += take - take / 4;
            }
            yield break;
        }

        if (stage.Task == "sentence-similarity" && config.PairScore)
        {
            // A cross-encoder operates on a pair. Keep the shorter sentence intact whenever
            // possible. For two long inputs, cover every pair of windows in stable order.
            var left = tokenizer.Ids(text);
            var right = tokenizer.Ids(stage.Text("other"));
            TextWindows.Pair(left.Length, right.Length, limit, specials.Length + separators.Length,
                out int leftStep, out int rightStep);
            for (int a = 0; a < left.Length; a += leftStep)
            for (int b = 0; b < right.Length; b += rightStep)
            {
                stage.Cancellation.ThrowIfCancellationRequested();
                int first = Math.Min(leftStep, left.Length - a);
                int second = Math.Min(rightStep, right.Length - b);
                long[] ids = [.. start, .. left.AsSpan(a, first), .. separators, .. right.AsSpan(b, second), end];
                var types = new long[ids.Length];
                if (config.TypeVocabSize > 1) Array.Fill(types, 1L, ids.Length - second - 1, second + 1);
                yield return new(0, ids, types, start.Length, first + second);
            }
            yield break;
        }

        if (stage.Task == "zero-shot-classification")
        {
            Labels = stage.Parameters.Inputs["labels"].EnumerateArray().Select(x => x.GetString()!).ToArray();
            var content = tokenizer.Ids(text);
            for (int i = 0; i < Labels.Length; i++)
            {
                var hypothesis = tokenizer.Ids($"This example is {Labels[i]}.");
                int room = limit - hypothesis.Length - separators.Length - specials.Length;
                if (room <= 0) throw new InvalidDataException("Label exceeds model context.");
                foreach (var segment in content.Chunk(room))
                {
                    long[] ids = [.. start, .. segment, .. separators, .. hypothesis, end];
                    var types = new long[ids.Length];
                    if (config.TypeVocabSize > 1) Array.Fill(types, 1L, ids.Length - hypothesis.Length - 1, hypothesis.Length + 1);
                    yield return new(i, ids, types, start.Length, segment.Length);
                }
            }
            yield break;
        }

        string[] texts = stage.Task == "sentence-similarity" ? [text, stage.Text("other")] : [text];
        if (limit <= specials.Length) throw new InvalidDataException("No room for text in this model.");
        for (int row = 0; row < texts.Length; row++)
        {
            TokenSpan[]? offsets = null;
            long[] content;
            if (stage.Task == "token-classification") (content, offsets) = WithSpans(texts[row]);
            else content = tokenizer.Ids(texts[row]);
            int length = limit - specials.Length;
            for (int first = 0; first < content.Length; first += length)
            {
                int count = Math.Min(length, content.Length - first);
                long[] ids = [.. start, .. content.AsSpan(first, count), end];
                yield return new(row, ids, new long[ids.Length], start.Length, count, Spans: offsets?[first..(first + count)]);
            }
        }
    }

    private (long[] Ids, TokenSpan[] Spans) WithSpans(string text)
    {
        var encoded = tokenizer.Encode(text, offsets: true);
        int[]? map = null;
        if (text.Any(char.IsSurrogate))
        {
            var indices = new List<int> { 0 };
            foreach (var rune in text.EnumerateRunes()) indices.Add(indices[^1] + rune.Utf16SequenceLength);
            map = indices.ToArray();
        }
        int Index(ulong offset) => map == null ? checked((int)offset) : map[checked((int)offset)];
        return (encoded.Ids.Select(i => (long)i).ToArray(),
            encoded.Offsets.Select(o => new TokenSpan(Index(o.Start), Index(o.End))).ToArray());
    }
}
