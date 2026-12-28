using InfiniteGPU.PythonBridge;

namespace InfiniteGPU.PythonBridgeTests;

/// <summary>Exercise each wire operation through the common C# binder and real CPU provider.</summary>
internal static class OpcodeChecks
{
    internal static void Run(IFxExecutor executor)
    {
        var seen = new HashSet<FxOp>();
        const double x = .5;
        FxTensor a = Float((float)x);
        FxTensor b = Float(2);
        FxTensor yes = new(FxElementType.Bool, [1, 1], [1]);
        FxTensor no = new(FxElementType.Bool, [1, 1], [0]);

        Unary(FxOp.Abs, x);
        Unary(FxOp.Acos, Math.Acos(x));
        Unary(FxOp.Acosh, Math.Acosh(2), b);
        Unary(FxOp.Asin, Math.Asin(x));
        Unary(FxOp.Asinh, Math.Asinh(x));
        Unary(FxOp.Atan, Math.Atan(x));
        Unary(FxOp.Atanh, Math.Atanh(x));
        Unary(FxOp.Ceil, 1);
        Unary(FxOp.Cos, Math.Cos(x), derivative: -Math.Sin(x));
        Unary(FxOp.Cosh, Math.Cosh(x));
        Unary(FxOp.Erf, .5204998778130465);
        Unary(FxOp.Exp, Math.Exp(x), derivative: Math.Exp(x));
        Unary(FxOp.Floor, 0);
        Unary(FxOp.Log, Math.Log(x), derivative: 1 / x);
        Unary(FxOp.Neg, -x, derivative: -1);
        Unary(FxOp.Reciprocal, 1 / x);
        Unary(FxOp.Relu, x);
        Unary(FxOp.Round, 0);
        double sigmoid = 1 / (1 + Math.Exp(-x));
        Unary(FxOp.Sigmoid, sigmoid, derivative: sigmoid * (1 - sigmoid));
        Unary(FxOp.Sign, 1);
        Unary(FxOp.Sin, Math.Sin(x), derivative: Math.Cos(x));
        Unary(FxOp.Sinh, Math.Sinh(x));
        Unary(FxOp.Sqrt, Math.Sqrt(x));
        Unary(FxOp.Square, x * x, derivative: 2 * x);
        Unary(FxOp.Tan, Math.Tan(x));
        Unary(FxOp.Tanh, Math.Tanh(x), derivative: 1 - Math.Pow(Math.Tanh(x), 2));
        Unary(FxOp.Sum, x, derivative: 1);
        Unary(FxOp.Mean, x, derivative: 1);
        Unary(FxOp.Max, x);
        Unary(FxOp.Min, x);
        Unary(FxOp.Product, x);

        Binary(FxOp.Add, x + 2, [1, 1]);
        Binary(FxOp.Subtract, x - 2, [1, -1]);
        Binary(FxOp.Multiply, x * 2, [2, x]);
        Binary(FxOp.Divide, x / 2);
        Binary(FxOp.MatMul, x * 2);
        Binary(FxOp.Power, x * x);
        Binary(FxOp.Maximum, 2);
        Binary(FxOp.Minimum, x);
        Predicate(FxOp.Equal, a, false, b);
        Predicate(FxOp.Less, a, true, b);
        Predicate(FxOp.LessOrEqual, a, true, a);
        Predicate(FxOp.Greater, a, false, b);
        Predicate(FxOp.GreaterOrEqual, a, true, a);
        Predicate(FxOp.LogicalNot, yes, false);
        Predicate(FxOp.LogicalAnd, yes, false, no);
        Predicate(FxOp.LogicalOr, yes, true, no);
        Predicate(FxOp.LogicalXor, yes, true, no);
        Predicate(FxOp.IsNaN, Float(float.NaN), true);

        foreach (var op in new[] { FxOp.Softmax, FxOp.LogSoftmax, FxOp.SumAxis, FxOp.MeanAxis, FxOp.SumAxisKeep })
            Numeric([a], new(op, 0, Scalar: 1), op switch { FxOp.Softmax => 1, FxOp.LogSoftmax => 0, _ => x });
        // A transpose is a view and may only feed internal operations.
        var vector = new FxTensor(FxElementType.Float32, [1, 2], [.. a.Data, .. b.Data]);
        FxRegion transpose = new(0, 1, [new(FxOp.Transpose2D, 0), new(FxOp.MatMul, 0, 1)], [2]);
        Equal(executor.Execute(transpose, [vector], default).Single(), 4.25, FxOp.Transpose2D);
        seen.Add(FxOp.Transpose2D);
        AtenChecks.Run();
        seen.Add(FxOp.Aten);
        if (!seen.SetEquals(Enum.GetValues<FxOp>())) throw new InvalidDataException("Missing FX operator test.");
        Console.WriteLine($"PASS {seen.Count} FX operation codes on ORT CPU, including 13 first-order derivatives.");

        void Unary(FxOp op, double expected, FxTensor? input = null, double? derivative = null) =>
            Numeric([input ?? a], new(op, 0), expected, derivative.HasValue ? [derivative.Value] : null);

        void Binary(FxOp op, double expected, double[]? derivatives = null) =>
            Numeric([a, b], new(op, 0, 1), expected, derivatives);

        void Numeric(FxTensor[] inputs, FxStep step, double expected, double[]? derivatives = null)
        {
            FxRegion region = new(0, inputs.Length, [step], [inputs.Length]);
            var actual = executor.Execute(derivatives == null ? region : FxGradients.Forward(region), inputs, default).Single();
            Equal(actual, expected, step.Op);
            seen.Add(step.Op);
            if (derivatives == null) return;
            var seed = new FxTensor(FxElementType.Float32, actual.Shape, BitConverter.GetBytes(1f));
            var backward = FxGradients.Backward(region, [.. inputs, actual], [seed]);
            RequireConnected(new FxBinding(backward.Region, backward.Inputs, 1024, default));
            if (step.Op == FxOp.Add && backward.Inputs is not [_])
                throw new InvalidDataException("Addition must delegate only the incoming cotangent.");
            var gradients = executor.Execute(backward.Region, backward.Inputs, default);
            if (gradients.Count != derivatives.Length) throw new InvalidDataException($"Missing {step.Op} derivative.");
            for (int i = 0; i < gradients.Count; ++i) Equal(gradients[i], derivatives[i], step.Op);
        }

        void Predicate(FxOp op, FxTensor first, bool expected, FxTensor? second = null)
        {
            FxTensor[] inputs = second == null ? [first] : [first, second];
            FxRegion region = new(0, inputs.Length, [new(op, 0, second == null ? null : 1)], [inputs.Length]);
            var actual = executor.Execute(region, inputs, default).Single();
            if (actual.Type != FxElementType.Bool || actual.Data.Length != 1 || actual.Data[0] != (expected ? 1 : 0))
                throw new InvalidDataException($"Incorrect {op} predicate.");
            seen.Add(op);
        }
    }

    private static FxTensor Float(float value) => new(FxElementType.Float32, [1, 1], BitConverter.GetBytes(value));

    private static void RequireConnected(FxBinding binding)
    {
        var program = binding.Program;
        var live = program.Outputs.ToHashSet();
        for (int i = program.Steps.Length - 1; i >= 0; --i)
        {
            if (!live.Contains(program.InputCount + i)) throw new InvalidDataException("Unused derivative operation.");
            live.UnionWith(program.Steps[i].Inputs);
        }
        if (live.Count != program.Values.Length) throw new InvalidDataException("Unused derivative input.");
    }

    private static void Equal(FxTensor actual, double expected, FxOp op)
    {
        if (actual.Type != FxElementType.Float32 || actual.Data.Length != 4 ||
            !(Math.Abs(BitConverter.ToSingle(actual.Data) - expected) < 1e-6))
            throw new InvalidDataException($"Incorrect {op} result.");
    }
}
