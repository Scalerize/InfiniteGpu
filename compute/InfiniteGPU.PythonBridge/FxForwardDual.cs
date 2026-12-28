using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.PythonBridge;

/// <summary>Lower the dual number into ordinary dense slots before planning or transport.
/// A consumer must explicitly unpack the pair. A tangent is never discarded implicitly.</summary>
internal sealed class FxForwardDual(int inputs, List<FxStep> steps)
{
    internal readonly record struct Pair(int Primal, int Tangent);

    internal static void CheckInputs(TensorSpec primal, TensorSpec tangent)
    {
        if (primal.Type != ScalarType.Float32 || tangent.Type != primal.Type ||
            primal.VariableAxis != null || tangent.VariableAxis != null ||
            !primal.Dimensions.AsSpan().SequenceEqual(tangent.Dimensions.AsSpan())) throw Invalid();
    }

    internal Pair Project(LibrarySchema schema, Pair pair, long level, int? destination = null)
    {
        if (level != 0 || schema.WritesState != destination.HasValue || !Valid(pair.Primal) ||
            !Valid(pair.Tangent)) throw Invalid();
        if (destination is { } output && (output < inputs || !Valid(output) || output == pair.Primal ||
            output == pair.Tangent || steps[output - inputs].Call is not { Name: "clone", Slots: [var origin] } ||
            origin != pair.Primal)) throw Invalid();

        return AtenOperations.DualKind(schema) switch
        {
            DualTransform.Create or DualTransform.Unpack => pair,
            DualTransform.Primal => new(pair.Primal, -1),
            DualTransform.CopyPrimal => new(Copy(pair.Primal, destination), -1),
            DualTransform.CopyPair => new(Copy(pair.Primal, destination), Copy(pair.Tangent, null)),
            _ => throw Invalid()
        };
    }

    internal Pair Unary(FxOp operation, Pair input)
    {
        int x = input.Primal, dx = input.Tangent;
        int y = Emit(new(operation, x));
        int dy = operation switch
        {
            FxOp.Neg => Emit(new(FxOp.Neg, dx)),
            FxOp.Exp => Multiply(y, dx),
            FxOp.Log => Emit(new(FxOp.Divide, dx, x)),
            FxOp.Sin => Multiply(Emit(new(FxOp.Cos, x)), dx),
            FxOp.Cos => Multiply(Emit(new(FxOp.Neg, Emit(new(FxOp.Sin, x)))), dx),
            FxOp.Square => Multiply(Emit(new(FxOp.Multiply, x, Scalar: 2)), dx),
            _ => throw Invalid()
        };
        return new(y, dy);
    }

    internal Pair Binary(FxOp operation, Pair a, Pair b)
    {
        int y = Emit(new(operation, a.Primal, b.Primal));
        if (operation is FxOp.Add or FxOp.Subtract)
            return new(y, Emit(new(operation, a.Tangent, b.Tangent)));
        if (operation is not (FxOp.Multiply or FxOp.MatMul)) throw Invalid();
        int left = Emit(new(operation, a.Tangent, b.Primal));
        int right = a == b && operation == FxOp.Multiply ? left : Emit(new(operation, a.Primal, b.Tangent));
        return new(y, Emit(new(FxOp.Add, left, right)));
    }

    private int Multiply(int a, int b) => Emit(new(FxOp.Multiply, a, b));

    private int Copy(int value, int? destination) => destination is { } target
        ? Emit(new(FxOp.Aten, target, Call: new("copy", "", [target, value], new())))
        : Emit(new(FxOp.Aten, value, Call: new("clone", "", [value], new())));

    private int Emit(FxStep step)
    {
        if (steps.Count >= InfiniteGPU.Runtime.TensorRegion.MaximumSteps) throw Invalid();
        int id = inputs + steps.Count;
        step.Validate(id);
        steps.Add(step);
        return id;
    }

    private bool Valid(int id) => (uint)id < (uint)(inputs + steps.Count);
    private static NotSupportedException Invalid() => new("Unsupported forward differential or escaping destination.");
}
