using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.Compute.Planning;

/// <summary>Size of an archive is affine in the assigned heads and channels. Measure the physical
/// checkpoint once, including heterogeneous dtypes, then compare candidates without tensor scans.</summary>
internal readonly partial record struct TensorStorage(long Shared, long Leader, long Query, long KeyValue, long Neuron)
{
    internal TensorAlignment Alignment { get; init; } = TensorAlignment.Dense;
    internal double NeuronBytes => Neuron / (double)Alignment.Neurons;
    internal long AttentionShared { get; init; }
    internal long TokenShared { get; init; }
    internal double TokenBytes => TokenGroup / (double)Alignment.Tokens;
    internal long TokenGroup { get; private init; }
    private long VocabularyRows { get; init; }
    private bool Tied { get; init; }
    private TransformerShape? DenseModel { get; init; }
    private KeyValuePair<Stripes, long>[]? Gaps { get; init; }

    internal long Bytes(TensorSlice slice)
    {
        checked
        {
            long bytes = Shared - (slice.Heads == 0 ? AttentionShared : 0) + (slice.Index == 0 ? Leader : 0) +
                Query * (slice.Heads / Alignment.Heads) + KeyValue * (slice.KeyValueHeads / Alignment.KeyValueHeads) +
                Neuron * (slice.Neurons / Alignment.Neurons);
            // The input provider already owns every lookup row. A tied output
            // on this provider needs a view of those rows and no second copy.
            if (slice.TokenCount == 0 || slice.Index == 0 && Tied) return bytes;
            return bytes + (slice.Index == 0 ? -VocabularyRows : TokenShared) +
                TokenGroup * (slice.TokenCount / Alignment.Tokens);
        }
    }

    internal static TensorStorage Measure(TransformerShape model, int sourceBytes)
    {
        if (model.Gated != null) return model.Gated.SliceStorage(model) ??
            throw new InvalidDataException("The selected projection groups cannot be divided.");
        if (model.Hybrid != null) return model.Hybrid.Layout.SliceStorage(model) ??
            throw new InvalidDataException("The selected hybrid operators cannot be divided.");
        if (model.Storage != null) return model.Storage.SliceStorage(model);
        checked
        {
            long layer = (long)sourceBytes * model.Layers;
            long width = model.Width;
            long vocabulary = model.EmbeddingElements * sourceBytes;
            if (model.StateSpace is { } state)
            {
                long first = ((model.Tied ? 1 : 2) * model.EmbeddingElements + model.FinalElements) * sourceBytes +
                    (state.Bias ? width * layer : 0);
                long perChannel = state.BlockElements(width, 1) - state.BlockElements(width, 0);
                long gaps = (width > TensorSource.SeparateRows ? width - 1 : 0) +
                    (state.Projected > TensorSource.SeparateRows ? state.Projected - 1L : 0);
                var axis = new Stripes(Axis.Neurons, model.Expansion, (long)model.Expansion * sourceBytes);
                return new(width * layer, first, 0, 0, perChannel * layer)
                {
                    TokenGroup = width * sourceBytes, VocabularyRows = vocabulary, Tied = model.Tied,
                    Gaps = gaps == 0 ? null : [new(axis, gaps * model.Layers)]
                };
            }
            if (model.Absolute != null)
            {
                long first = ((model.Tied ? 1 : 2) * model.EmbeddingElements + model.PositionElements +
                    model.FinalElements) * sourceBytes + 2 * width * layer;
                return new(4 * width * layer, first, (4 * width + 3) * layer * model.HeadWidth,
                    0, (2 * width + 1) * layer)
                {
                    TokenGroup = width * sourceBytes, VocabularyRows = vocabulary, Tied = model.Tied,
                    AttentionShared = 2 * width * layer, DenseModel = model
                };
            }
            long shared = ((model.Residuals == null ? 2 : 4) * width +
                (model.QueryKeyNorm ? 2L * model.HeadWidth : 0)) * layer + model.SharedWeightBytes;
            long leader = (model.FinalElements + (model.Tied ? 1 : 2) * model.EmbeddingElements) * sourceBytes +
                ((model.OutputBias ? width : 0) + (model.FeedForwardBias ? width : 0)) * layer;
            long query = layer * model.HeadWidth * (2 * width + (model.AttentionBias ? 1 : 0));
            long keyValue = 2 * layer * model.HeadWidth * (width + (model.AttentionBias ? 1 : 0));
            return new(shared, leader, query, keyValue, layer * (3 * width + (model.FeedForwardBias ? 2 : 0)))
            {
                TokenGroup = width * sourceBytes, VocabularyRows = vocabulary, Tied = model.Tied,
                AttentionShared = shared - (model.Residuals == null ? 1 : 2) * width * layer, DenseModel = model
            };
        }
    }

    internal static TensorStorage? Mixed(TransformerShape model, IEnumerable<TensorShape> tensors)
    {
        long shared = 0, leader = 0, query = 0, kv = 0, neuron = 0, attention = 0, vocabulary = 0, tokenShared = 0;
        var gaps = new Dictionary<Stripes, long>();
        var alignment = TensorAlignment.Dense;
        foreach (var t in tensors)
        {
            var component = WeightLayout.Component(model, t.Name, t.Packing);
            if (alignment.Include(model, t, component) is not { } next) return null;
            alignment = next;
            Add(component, t, t.Packing);
            if (t.Packing is not { } format) continue;
            foreach (var side in format.Parameters(t))
                Add(WeightLayout.Component(model, side.Name, format), side, format);
        }
        int heads = model.StateSpace == null ? model.Heads / alignment.Heads : 1;
        int keys = model.StateSpace == null ? model.KeyValueHeads / alignment.KeyValueHeads : 1;
        int units = model.Expansion / alignment.Neurons;
        if (heads < 1 || keys < 1 || units < 1 || query % heads != 0 || kv % keys != 0 || neuron % units != 0)
            return null;
        int tokens = model.Vocabulary / alignment.Tokens;
        if (tokens < 1 || vocabulary % tokens != 0) return null;
        return new TensorStorage(shared, leader, query / heads, kv / keys, neuron / units)
        {
            Alignment = alignment, AttentionShared = attention, TokenShared = tokenShared,
            TokenGroup = vocabulary / tokens, VocabularyRows = vocabulary, Tied = model.Tied,
            Gaps = gaps.ToArray()
        };

        void Add(TensorComponent component, TensorShape tensor, GroupedPacking? format)
        {
            long bytes = tensor.StorageBytes(sizeof(float));
            IncludeGaps(gaps, model, component, tensor, format, bytes);
            checked
            {
                switch (component)
                {
                    case TensorComponent.Leader: leader += bytes; break;
                    case TensorComponent.VocabularyRows: vocabulary += bytes; leader += bytes; break;
                    case TensorComponent.VocabularyShared: tokenShared += bytes; leader += bytes; break;
                    case TensorComponent.AttentionShared: attention += bytes; shared += bytes; break;
                    case var axis when axis.HeadAxis():
                        query += bytes;
                        break;
                    case TensorComponent.KeyValueRows: kv += bytes; break;
                    case TensorComponent.FeedForwardRows or TensorComponent.FeedForwardInputs or
                        TensorComponent.StateInput or TensorComponent.StateFilter or
                        TensorComponent.ExpertRows or TensorComponent.ExpertInputs or TensorComponent.FusedExpertRows or
                        TensorComponent.SharedExpertRows or TensorComponent.SharedExpertInputs: neuron += bytes; break;
                    case TensorComponent.Shared: shared += bytes; break;
                    default: throw new InvalidDataException("Unknown tensor axis.");
                }
            }
        }
    }
}
