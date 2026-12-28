using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;
using static InfiniteGPU.Compute.Operators.OperationKind;

namespace InfiniteGPU.LiteRTTests;

internal sealed partial record Fixture
{
    private static Fixture Pointwise()
    {
        float[] x = [-2, -.25f, .5f, 1.5f, 2.5f, 3.25f];
        float[] y = [2, 3, 1, 2, 1, 2];
        var steps = new List<RegionStep>();
        var expected = new List<float[]>();
        var shape = F(2, 3);
        Unary(Abs, MathF.Abs);
        Unary(Ceil, MathF.Ceiling);
        Unary(Cos, MathF.Cos);
        Unary(Exp, MathF.Exp);
        Unary(Floor, MathF.Floor);
        Unary(Log, MathF.Log, 1);
        Unary(Neg, t => -t);
        Unary(Relu, t => Math.Max(0, t));
        Unary(Round, MathF.Round);
        Unary(Sigmoid, t => 1 / (1 + MathF.Exp(-t)));
        Unary(Sign, t => MathF.Sign(t));
        Unary(Sin, MathF.Sin);
        Unary(Sqrt, MathF.Sqrt, 1);
        Unary(Tanh, MathF.Tanh);
        Append(new ActivationOperation(HardSwish), [0], x.Select(t => t * Math.Clamp(t + 3, 0, 6) / 6));
        Append(new ActivationOperation(Elu), [0], x.Select(t => t >= 0 ? t : MathF.Exp(t) - 1));
        Binary(Add, (a, b) => a + b);
        Binary(Sub, (a, b) => a - b);
        Binary(Mul, (a, b) => a * b);
        Binary(Div, (a, b) => a / b);
        Binary(Pow, MathF.Pow);
        Binary(Max, MathF.Max);
        Binary(Min, MathF.Min);
        Binary(PRelu, (a, b) => a < 0 ? a * b : a);
        Append(new TensorOperation(Sum), [0, 1, 0], x.Zip(y, (a, b) => a + b + a));
        Append(new Clip(true, false), [0, 2], x.Select(a => MathF.Max(a, .5f)));
        Append(new Clip(false, true), [0, 2], x.Select(a => MathF.Min(a, .5f)));
        return new("pointwise", new([shape, shape, F()], steps, [.. Enumerable.Range(3, steps.Count)], 2048),
            [Data(x), Data(y), Data(.5f)], [.. expected]);

        void Unary(OperationKind op, Func<float, float> result, int input = 0) =>
            Append(new TensorOperation(op), [input], (input == 0 ? x : y).Select(result));
        void Binary(OperationKind op, Func<float, float, float> result) =>
            Append(new TensorOperation(op), [0, 1], x.Zip(y, result));
        void Append(PortableOperation op, int[] inputs, IEnumerable<float> result)
        {
            steps.Add(new(op, [.. inputs]));
            expected.Add([.. result]);
        }
    }

    private static Fixture Predicates()
    {
        float[] x = [-1, 0, 1, 3], y = [3, 0, -1, 3];
        var steps = new List<RegionStep>();
        var outputs = new List<int>();
        var expected = new List<float[]>();
        int equal = Compare(Equal, (a, b) => a == b);
        Compare(NotEqual, (a, b) => a != b);
        int greater = Compare(Greater, (a, b) => a > b);
        Compare(GreaterOrEqual, (a, b) => a >= b);
        Compare(Less, (a, b) => a < b);
        Compare(LessOrEqual, (a, b) => a <= b);
        int mask = Logical(Not, [equal], (a, b) => a != b);
        Logical(Or, [equal, greater], (a, b) => a >= b);
        Logical(And, [mask, greater], (a, b) => a > b);
        Logical(Xor, [mask, greater], (a, b) => a < b);
        return new("predicates", new([F(4), F(4), F(4), F(4)], steps, outputs, 1024),
            [Data(x), Data(y), Data(7, 7, 7, 7), Data(-2, -2, -2, -2)], [.. expected]);

        int Compare(OperationKind op, Func<float, float, bool> predicate) => Logical(op, [0, 1], predicate);
        int Logical(OperationKind op, int[] operands, Func<float, float, bool> predicate)
        {
            int slot = 4 + steps.Count;
            steps.Add(new(new TensorOperation(op), [.. operands]));
            steps.Add(new(new TensorOperation(Where), [slot, 2, 3]));
            outputs.Add(slot + 1);
            expected.Add([.. x.Zip(y, (a, b) => predicate(a, b) ? 7f : -2f)]);
            return slot;
        }
    }
}
