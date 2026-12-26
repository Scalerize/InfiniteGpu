using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.Compute.Planning;

/// <summary>Smallest independent groups of heads and channels in the original
/// checkpoint. A cut cannot split a packed word, a quantization block or a
/// dynamically calibrated activation group.</summary>
internal readonly record struct TensorAlignment(int Heads, int KeyValueHeads, int Neurons)
{
    internal static TensorAlignment Dense => new(1, 1, 1);
    internal int Tokens { get; init; } = 1;
    internal int KeyStep(int queriesPerKey) => Lcm(KeyValueHeads, Heads / Gcd(Heads, queriesPerKey));
    internal static TensorAlignment? For(TransformerShape model) =>
        model.Gated != null ? model.Gated.SliceStorage(model)?.Alignment :
        model.Hybrid != null ? model.Hybrid.Layout.SliceStorage(model)?.Alignment :
        model.Storage == null ? Dense : model.Storage.SliceAlignment(model);

    internal TensorAlignment? Include(TransformerShape model, TensorShape tensor, TensorComponent component)
    {
        if (component is TensorComponent.Leader or TensorComponent.Shared or TensorComponent.AttentionShared or
            TensorComponent.VocabularyShared) return this;
        if (component == TensorComponent.VocabularyRows)
        {
            int rows = tensor.Packing switch
            {
                { Channels: true } channels => 32 / Gcd(32, channels.Bits),
                { Scales: { Layout: ScaleLayout.Grid } scales } when scales.Rows < model.Vocabulary => scales.Rows,
                _ => 1
            };
            return this with { Tokens = model.Vocabulary % rows == 0 ? rows : model.Vocabulary };
        }
        bool inputs = WeightLayout.Inputs(component);
        bool kv = component == TensorComponent.KeyValueRows;
        int width = WeightLayout.ChannelWidth(model, component);
        int multiple = 1;
        if (inputs && (model.Gated != null || model.Hybrid != null && tensor.Packing == null))
        {
            // Gated checkpoints carry a separate scale plane per 32 MXFP8
            // or 16 NVFP4 inputs. W4A4 uses the same group of 16 activations.
            if (tensor.Name.EndsWith(".weight_scale_inv", StringComparison.Ordinal)) multiple = 32;
            else if (tensor.Name.EndsWith(".weight_scale", StringComparison.Ordinal)) multiple = 16;
        }
        if (inputs && tensor.Encoding is { } encoding)
            multiple = GgmlBlock.For(encoding).Elements;
        if (tensor.Packing is { } format)
        {
            if (model.Absolute != null) return null;
            int word = 32 / Gcd(32, format.Bits);
            if (format.Channels)
            {
                // AWQ packs outputs only. In GPTQ the zeros are packed across
                // outputs and the codes across inputs. Indexed rows keep all
                // original scale groups and their own slice of g_idx.
                if (!inputs || format.Order != PackingOrder.AwqGemm) multiple = word;
                if (inputs && !format.Indexed && format.GroupSize < width &&
                    !Include(format.GroupSize)) return null;
            }
            else if (format.Scales is { } scales)
            {
                int axis = inputs ? format.GroupSize : scales.Rows;
                long rows = component == TensorComponent.FusedExpertRows ? 2L * width : width;
                if (scales.Layout == ScaleLayout.Grid && axis < rows && !Include(axis)) return null;
                // A zero-size dynamic group spans the original token. Splitting
                // it would silently change its quantization scale.
                if (inputs && scales.Input is { ScaleType: null } calibration &&
                    !Include(calibration.GroupSize)) return null;
            }
            else if (inputs && (!Include(word) || !Include(format.GroupSize))) return null;
        }
        if (multiple < 1 || width % multiple != 0) return null;
        if (component.OperatorAxis())
        {
            var projection = ProjectionBands.For(model, component);
            int band = width / projection.Tiles;
            // A packed group cannot straddle the cut within any band. A
            // transposed unequal Q/K/V is still valid as one attention task.
            if (band % multiple != 0 || projection.WideBands != 0 && tensor.Packing is { Channels: true })
                return this with { Heads = model.Heads };
            int groups = Gcd(model.Delta?.KeyHeads ?? model.Width, band / multiple);
            int step = model.Heads / Gcd(model.Heads, groups);
            return this with { Heads = Lcm(Heads, step) };
        }
        if (!component.HeadAxis() && !kv)
        {
            // Dense, routed and shared branches use the same fractional interval.
            // Its limits must land on complete groups of every physical width.
            int band = component == TensorComponent.StateInput ? model.Expansion : width;
            if (band % multiple != 0) return null;
            int step = model.Expansion / Gcd(model.Expansion, band / multiple);
            return this with { Neurons = Lcm(Neurons, step) };
        }
        int group = multiple / Gcd(multiple, WeightLayout.ChannelsPerHead(model, component));
        return kv ? this with { KeyValueHeads = Lcm(KeyValueHeads, group) } :
            this with { Heads = Lcm(Heads, group) };

        bool Include(int interval)
        {
            if (interval < 1 || width % interval != 0 || width % multiple != 0) return false;
            multiple = Lcm(multiple, interval);
            return true;
        }
    }

    internal static int Lcm(int a, int b) => checked(a / Gcd(a, b) * b);

    internal static int Gcd(int a, int b)
    {
        while (b != 0) (a, b) = (b, a % b);
        return a;
    }
}
