using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Speech;

/// <summary>Greedy CTC for both a linear output and a pointwise temporal projection.</summary>
internal sealed class CtcProjection(ModelWeights weights, string key, int blank, List<long> transcript,
    CancellationToken cancellation)
{
    private long _previous = -1;
    internal int Vocabulary { get; private set; }

    internal void Consume(Tensor input)
    {
        using var scope = NewDisposeScope();
        cancellation.ThrowIfCancellationRequested();
        var shape = weights.Describe(key + ".weight").Dimensions;
        int width = checked((int)input.size(-1));
        int frames = checked((int)(input.numel() / width));
        Vocabulary = checked((int)shape[0]);
        bool convolution = shape.Length == 3;
        if ((uint)blank >= Vocabulary || convolution && shape[2] != 1)
            throw new InvalidDataException("Invalid CTC projection.");
        int tile = CtcScores.Columns(Vocabulary, width, frames);
        if (tile == Vocabulary)
        {
            var logits = Project(0, tile);
            Collapse(MemoryMarshal.Cast<byte, long>(logits.argmax(-1).contiguous().bytes));
            return;
        }

        var maxima = new float[frames];
        var winners = new long[frames];
        for (int first = 0; first < Vocabulary;)
        {
            using var part = NewDisposeScope();
            cancellation.ThrowIfCancellationRequested();
            int count = Math.Min(tile, Vocabulary - first);
            var (scores, ids) = Project(first, count).max(-1, false);
            var values = MemoryMarshal.Cast<byte, float>(scores.contiguous().bytes);
            var indices = MemoryMarshal.Cast<byte, long>(ids.contiguous().bytes);
            // Strict comparison keeps the lowest ID on an exact tie, even across tiles.
            for (int row = 0; row < frames; row++)
                if (first == 0 || values[row] > maxima[row])
                {
                    maxima[row] = values[row];
                    winners[row] = first + indices[row];
                }
            first += count;
        }
        Collapse(winners);

        Tensor Project(int first, int count)
        {
            if (!convolution) return count == Vocabulary ? weights.Linear(input, key) :
                weights.ProjectRows(input, key, first, count);
            var matrix = weights[key + ".weight"].squeeze(-1);
            var bias = weights.Optional(key + ".bias");
            if (count != Vocabulary)
            {
                matrix = matrix.narrow(0, first, count);
                bias = bias?.narrow(0, first, count);
            }
            return weights.Linear(input, matrix, bias);
        }
    }

    private void Collapse(ReadOnlySpan<long> ids)
    {
        foreach (long symbol in ids)
        {
            if (symbol != blank && symbol != _previous) transcript.Add(symbol);
            _previous = symbol;
        }
    }
}
