using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge.CPython;
using static InfiniteGPU.PythonBridge.CPython.Api;
using static InfiniteGPU.PythonBridge.CPython.Frame;

namespace InfiniteGPU.PythonBridge;

internal sealed partial class AtenDispatcher
{
    private readonly Dictionary<nint, string> _losses = [];

    private FxStep ReadLoss(Frame frame, nint args, nint kwargs, Dictionary<nint, int> slots, string loss)
    {
        Span<nint> values = stackalloc nint[10];
        nint reduction;
        var operands = new List<int>();
        var attributes = new List<AtenArgument>();
        if (loss is "margin_ranking_loss" or "cosine_embedding_loss" or "triplet_margin_loss")
        {
            bool triplet = loss == "triplet_margin_loss";
            if (triplet)
            {
                Arguments(frame, args, kwargs, ["anchor", "positive", "negative", "margin", "p", "eps", "swap",
                    "size_average", "reduce", "reduction"], values);
                attributes.Add(new AtenNumber("p", Number(frame, values[4], 2)));
                attributes.Add(new AtenNumber("eps", Number(frame, values[5], 1e-6)));
                attributes.Add(new AtenFlag("swap", Flag(values[6])));
            }
            else
                Arguments(frame, args, kwargs, ["input1", "input2", "target", "margin", "size_average", "reduce",
                    "reduction"], values[..7]);
            int position = triplet ? 9 : 6;
            if (Specified(values[position - 1]) || Specified(values[position - 2]) ||
                !slots.TryGetValue(values[2], out int third)) throw Unsupported();
            operands.Add(third);
            attributes.Add(new AtenNumber("margin", Number(frame, values[3], triplet ? 1 : 0)));
            reduction = values[position];
        }
        else if (loss == "poisson_nll_loss")
        {
            Arguments(frame, args, kwargs, ["input", "target", "log_input", "full", "size_average", "eps",
                "reduce", "reduction"], values[..8]);
            if (Specified(values[4]) || Specified(values[6])) throw Unsupported();
            attributes.Add(new AtenFlag("log_input", Flag(values[2], true)));
            attributes.Add(new AtenFlag("full", Flag(values[3])));
            attributes.Add(new AtenNumber("eps", Number(frame, values[5], 1e-8)));
            reduction = values[7];
        }
        else if (loss == "binary_cross_entropy_with_logits")
        {
            Arguments(frame, args, kwargs, ["input", "target", "weight", "size_average", "reduce", "reduction",
                "pos_weight"], values[..7]);
            if (Specified(values[2]) || Specified(values[3]) || Specified(values[4]) || Specified(values[6]))
                throw Unsupported();
            reduction = values[5];
        }
        else if (loss == "hinge_embedding_loss")
        {
            Arguments(frame, args, kwargs, ["input", "target", "margin", "size_average", "reduce", "reduction"], values[..6]);
            if (Specified(values[3]) || Specified(values[4])) throw Unsupported();
            attributes.Add(new AtenNumber("margin", Number(frame, values[2], 1)));
            reduction = values[5];
        }
        else if (loss is "soft_margin_loss" or "kl_div")
        {
            if (loss == "kl_div")
            {
                Arguments(frame, args, kwargs, ["input", "target", "size_average", "reduce", "reduction", "log_target"], values[..6]);
                attributes.Add(new AtenFlag("log_target", Flag(values[5])));
            }
            else Arguments(frame, args, kwargs, ["input", "target", "size_average", "reduce", "reduction"], values[..5]);
            if (Specified(values[2]) || Specified(values[3])) throw Unsupported();
            reduction = values[4];
        }
        else if (loss is "cross_entropy_loss" or "nll_loss_nd")
        {
            bool logits = loss == "cross_entropy_loss";
            if (logits)
                Arguments(frame, args, kwargs, ["input", "target", "weight", "size_average", "ignore_index",
                    "reduce", "reduction", "label_smoothing"], values[..8]);
            else
                Arguments(frame, args, kwargs, ["input", "target", "weight", "size_average", "ignore_index",
                    "reduce", "reduction"], values[..7]);
            if (Specified(values[3]) || Specified(values[5])) throw Unsupported();
            if (Specified(values[2]))
                operands.Add(slots.TryGetValue(values[2], out int weight) ? weight : throw Unsupported());
            if (values[4] != 0)
            {
                if (frame.Type(values[4]) != _integer) throw Unsupported();
                attributes.Add(new AtenInteger("ignore_index", Int64(values[4])));
            }
            if (logits && values[7] != 0) attributes.Add(new AtenNumber("label_smoothing", Number(frame, values[7], 0)));
            reduction = values[6];
        }
        else if (loss == "huber_loss")
        {
            Arguments(frame, args, kwargs, ["input", "target", "reduction", "delta", "weight"], values[..5]);
            if (Specified(values[4])) throw Unsupported();
            attributes.Add(new AtenNumber("delta", Number(frame, values[3], 1)));
            reduction = values[2];
        }
        else
        {
            bool smooth = loss == "smooth_l1_loss";
            Arguments(frame, args, kwargs,
                ["input", "target", "size_average", "reduce", "reduction", smooth ? "beta" : "weight"], values[..6]);
            if (Specified(values[2]) || Specified(values[3]) || !smooth && Specified(values[5])) throw Unsupported();
            if (smooth) attributes.Add(new AtenNumber("beta", Number(frame, values[5], 1)));
            reduction = values[4];
        }
        if (!slots.TryGetValue(values[0], out int input) || !slots.TryGetValue(values[1], out int target) ||
            reduction != 0 && frame.Type(reduction) != _str) throw Unsupported();
        int mode = reduction == 0 ? 1 : Name(reduction) switch
        {
            "none" => 0, "mean" => 1, "sum" => 2, _ => throw Unsupported()
        };
        attributes.Add(new AtenInteger("reduction", mode));
        return new(FxOp.Aten, input, Call: new(loss, "", [input, target, .. operands], new([.. attributes])));

        bool Specified(nint value) => value != 0 && value != _none;
        bool Flag(nint value, bool fallback = false) => value == 0 ? fallback :
            frame.Type(value) == _boolean ? PyObject_IsTrue(value) != 0 : throw Unsupported();
    }
}
