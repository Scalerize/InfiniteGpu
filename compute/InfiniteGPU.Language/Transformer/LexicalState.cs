using InfiniteGPU.Compute.Models;
using static TorchSharp.torch;

namespace InfiniteGPU.Language.Transformer;

/// <summary>Per-sequence history for lexical lookups and their separate dilated convolution.</summary>
internal sealed class LexicalState : IDisposable
{
    private int[] _tokens = [];
    private Tensor? _history;

    internal ReadOnlySpan<int> Tokens => _tokens;

    internal Tensor History(Tensor values, PerLayerEmbedding geometry) =>
        _history ??= zeros(geometry.History, values.size(1), values.dtype, values.device).DetachFromDisposeScope();

    internal void Advance(ReadOnlySpan<int> tokens, PerLayerEmbedding geometry)
    {
        if (_tokens.Length == 0)
        {
            _tokens = new int[geometry.Order - 1];
            Array.Fill(_tokens, geometry.EndToken);
        }
        int take = Math.Min(tokens.Length, _tokens.Length);
        _tokens.AsSpan(take).CopyTo(_tokens);
        tokens[^take..].CopyTo(_tokens.AsSpan(_tokens.Length - take));
    }

    public void Dispose()
    {
        _history?.Dispose();
        _history = null;
        Array.Clear(_tokens);
        _tokens = [];
    }
}
