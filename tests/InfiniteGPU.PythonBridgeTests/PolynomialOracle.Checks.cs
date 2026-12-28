using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.PyTorch;

namespace InfiniteGPU.PythonBridgeTests;

internal static partial class PolynomialOracle
{
    internal static void Exercise(IRegionExecutor runtime, LibrarySchema schema)
    {
        var pure = schema.WritesState ? AtenOperations.FunctionalEquivalent(schema)! : schema;
        var arguments = pure.Overload switch
        {
            "n_scalar" => new AtenArguments(new AtenInteger("n", 3)),
            "x_scalar" => new AtenArguments(new AtenNumber("x", .5)),
            _ => new AtenArguments()
        };
        FxTensor[] inputs = pure.Overload switch
        {
            "n_scalar" => [Tensor([.5f])],
            "x_scalar" => [Tensor([3])],
            _ => [Tensor([.5f]), Tensor([3])]
        };
        int[] operands = Enumerable.Range(0, inputs.Length).ToArray();
        var steps = new List<FxStep>();
        if (schema.WritesState)
        {
            steps.Add(Clone(0));
            operands = [.. operands, inputs.Length];
        }
        steps.Add(new(FxOp.Aten, 0, Call: new(schema.Name, schema.Overload, operands, arguments)));
        if (schema.WritesState) steps.Add(Clone(inputs.Length + 1));
        var region = new FxRegion(0, inputs.Length, steps, [inputs.Length + steps.Count - 1]);
        var binding = FxBinding.ForExecution(region, inputs, 4096, false, default);
        var step = binding.Program.Steps[schema.WritesState ? 1 : 0];
        if (step.Operation is not OrthogonalPolynomial polynomial ||
            polynomial.Degree != (pure.Overload == "n_scalar" ? 3 : (int?)null) ||
            !ReferenceEquals(step.Contract?.Schema, schema))
            throw new InvalidDataException("A polynomial lost its source or degree.");
        var actual = new FxRegionExecutor(runtime, default, 4096).Execute(region, inputs, default).Single();
        // P3(1/2), including P3(0) for the shifted Chebyshev bases.
        double expected = polynomial.Family switch
        {
            PolynomialFamily.ShiftedChebyshevT or PolynomialFamily.ShiftedChebyshevU => 0,
            PolynomialFamily.ShiftedChebyshevV => 1,
            PolynomialFamily.Legendre => -.4375,
            PolynomialFamily.Laguerre => -7d / 48,
            PolynomialFamily.HermiteH => -5,
            PolynomialFamily.HermiteHe => -1.375,
            _ => -1
        };
        if (actual.Type != FxElementType.Float32 || actual.Shape is not [1] ||
            !(Math.Abs(BitConverter.ToSingle(actual.Data) - expected) < 1e-6))
            throw new InvalidDataException("Incorrect polynomial or argument order.");
    }

    internal static void RejectUnsupported()
    {
        const string name = "special_legendre_polynomial_p";
        var polynomial = new FxStep(FxOp.Aten, 0, Call: new(name, "", [0, 1], new()));
        var region = new FxRegion(0, 2, [polynomial], [2]);
        var x = Tensor([.5f]);
        foreach (float n in new[] { -1f, 9f, .5f, float.NaN, float.NegativeInfinity })
            Reject(region, [x, Tensor([n])]);
        Reject(region, [x, Tensor([2])], true);
        Reject(new(0, 1, [new(FxOp.Square, 0), polynomial], [2]), [x]);
        var write = new FxStep(FxOp.Aten, 0, Call: new(name, "x_scalar_out", [0, 1], new(new AtenNumber("x", .5))));
        Reject(new(0, 1, [Clone(0), write, Clone(2)], [3]), [Tensor([9])]);
        Reject(new(0, 1, [Clone(0), write, Clone(2)], [1, 3]), [Tensor([3])]);
        Reject(new(0, 2, [write, Clone(2)], [3]), [Tensor([3]), x]);

        static void Reject(FxRegion region, FxTensor[] values, bool training = false)
        {
            try { _ = FxBinding.ForExecution(region, values, 4096, training, default); }
            catch (Exception e) when (e is NotSupportedException or InvalidDataException) { return; }
            throw new InvalidDataException("An unsupported polynomial was admitted.");
        }
    }

    private static FxStep Clone(int slot) => new(FxOp.Aten, slot, Call: new("clone", "", [slot], new()));
    private static FxTensor Tensor(float[] data) =>
        new(FxElementType.Float32, [data.Length], MemoryMarshal.AsBytes(data.AsSpan()).ToArray());
}
