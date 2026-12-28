using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.Formats.PyTorch;

public static partial class AtenOperations
{
    private static void RegisterSpecialArithmetic(Dictionary<(string, string), OperationKind> entries)
    {
        Add(OperationKind.Atan2, "arctan2", "atan2", "arctan2.out", "arctan2_", "atan2.out", "atan2_");
        Add(OperationKind.CopySign, "copysign.Scalar", "copysign.Tensor", "copysign.Scalar_out", "copysign.out", "copysign_.Scalar", "copysign_.Tensor");
        Add(OperationKind.SignBit, "signbit");
        Add(OperationKind.NextAfter, "nextafter", "nextafter.out", "nextafter_");
        Add(OperationKind.Ldexp, "ldexp.Tensor", "ldexp.out", "ldexp_");
        Add(OperationKind.IsClose, "isclose");
        Add(OperationKind.Gcd, "gcd", "gcd.out", "gcd_");
        Add(OperationKind.Lcm, "lcm", "lcm.out", "lcm_");
        Add(OperationKind.Digamma, "digamma", "special_digamma", "special_psi", "digamma.out", "digamma_", "special_digamma.out", "special_psi.out");
        Add(OperationKind.PolyGamma, "polygamma", "special_polygamma", "polygamma.out", "polygamma_", "special_polygamma.out");
        Add(OperationKind.LogGamma, "lgamma", "special_gammaln", "lgamma.out", "lgamma_", "special_gammaln.out");
        Add(OperationKind.MvLogGamma, "mvlgamma", "special_multigammaln", "mvlgamma.out", "mvlgamma_", "special_multigammaln.out");
        Add(OperationKind.GammaP, "igamma", "special_gammainc", "igamma.out", "igamma_", "special_gammainc.out");
        Add(OperationKind.GammaQ, "igammac", "special_gammaincc", "igammac.out", "igammac_", "special_gammaincc.out");
        Add(OperationKind.HurwitzZeta, "special_zeta.other_scalar", "special_zeta.self_scalar", "special_zeta", "special_zeta.other_scalar_out", "special_zeta.out", "special_zeta.self_scalar_out");
        Add(OperationKind.AiryAi, "special_airy_ai", "special_airy_ai.out");
        Add(OperationKind.BesselJ0, "special_bessel_j0", "special_bessel_j0.out");
        Add(OperationKind.BesselJ1, "special_bessel_j1", "special_bessel_j1.out");
        Add(OperationKind.BesselY0, "special_bessel_y0", "special_bessel_y0.out");
        Add(OperationKind.BesselY1, "special_bessel_y1", "special_bessel_y1.out");
        Add(OperationKind.SphericalBesselJ0, "special_spherical_bessel_j0", "special_spherical_bessel_j0.out");
        Add(OperationKind.LogSigmoidGradient, "log_sigmoid_backward", "log_sigmoid_backward.grad_input");
        Add(OperationKind.GammaGradient, "_standard_gamma_grad", "_standard_gamma_grad.out");
        Add(OperationKind.DirichletGradient, "_dirichlet_grad", "_dirichlet_grad.out");
        Add(OperationKind.LogitGradient, "logit_backward", "logit_backward.grad_input");

        void Add(OperationKind kind, params ReadOnlySpan<string> names)
        {
            foreach (var name in names)
            {
                int dot = name.IndexOf('.');
                entries.Add(dot < 0 ? (name, "") : (name[..dot], name[(dot + 1)..]), kind);
            }
        }
    }

    private static bool OrderedNumericalOutput(LibrarySchema schema) =>
        schema is { Name: "polygamma" or "special_polygamma", Overload: "out",
            Attributes: [{ Name: "n", Position: 0, Type: "int", Required: true }],
            Inputs: [{ Name: "self", Position: 1 }, { Position: 2, Out: true }] };

    // The mutating call receives the tensor before the order. The pure call reverses
    // these positions, but the FX protocol keeps them in separate typed collections.
    private static LibrarySchema? PolyGammaEquivalent(LibrarySchema mutation)
    {
        var pure = Resolve("polygamma", "");
        return ReferenceEquals(mutation, Resolve("polygamma_", "")) &&
            mutation is { Mutable: true, Deprecated: false, Overload: "",
                Inputs: [{ Name: "self", Position: 0, Alias.Write: true }],
                Attributes: [{ Name: "n", Position: 1, Type: "int", Required: true }],
                Outputs: [{ Type: "Tensor", Alias.Write: true }] } &&
            pure is { Inputs: [{ Name: "self", Position: 1, Alias: null }],
                Attributes: [{ Name: "n", Position: 0, Type: "int", Required: true }] } &&
            Kind(pure) == OperationKind.PolyGamma ? pure : null;
    }

    private static AtenBinding BindSpecial(LibrarySchema schema, OperationKind kind,
        IReadOnlyList<TensorSpec> inputs, AtenArguments args)
    {
        long order = kind switch
        {
            OperationKind.MvLogGamma => args.Integer("p"),
            OperationKind.PolyGamma => args.Integer("n"),
            _ => 1
        };
        float epsilon = args.Get("eps") is null or AtenNone ? -1 : FloatLiteral(args.Get("eps"));
        var function = new SpecialArithmetic(kind, order, (float)args.Number("rtol", 1e-5),
            (float)args.Number("atol", 1e-8), args.Flag("equal_nan"), epsilon);
        if (schema.Overload is "Scalar" or "other_scalar" or "self_scalar")
        {
            bool reverse = schema.Overload == "self_scalar";
            var value = Literal(args.Get(reverse ? "self" : "other"));
            if (value.Type != ScalarType.Float32 || inputs.Count != 1) throw Unsupported();
            return new(function, reverse ? [1, 0] : [0, 1], [value],
                RegionShapes.Infer(function, [inputs[0], new(ScalarType.Float32, [])]));
        }
        return new(function, [.. Enumerable.Range(0, inputs.Count)], [], RegionShapes.Infer(function, [.. inputs]));
    }
}
