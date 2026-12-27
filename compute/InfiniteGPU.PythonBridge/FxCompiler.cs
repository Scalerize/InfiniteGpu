using InfiniteGPU.PythonBridge.CPython;
using static InfiniteGPU.PythonBridge.CPython.Frame;

namespace InfiniteGPU.PythonBridge;

internal sealed record FxPlan(FxRegion Region, int ArgumentCount, int[] TensorArguments, bool TupleResult)
{
    // Validate the actual shape at every invocation. Dynamo may reuse one
    // compilation with different dimensions and fresh parameters.
    internal int[][] InferShapes(FxTensor[] inputs)
    {
        var shapes = new int[inputs.Length + Region.Steps.Count][];
        for (int i = 0; i < inputs.Length; ++i)
        {
            if (inputs[i].Type != FxElementType.Float32) throw new InvalidDataException("Expected a float32 FX input.");
            shapes[i] = inputs[i].Shape;
        }
        for (int i = 0; i < Region.Steps.Count; ++i)
        {
            var step = Region.Steps[i];
            var shape = shapes[step.Input];
            if (step.Op == FxOp.Multiply)
            {
                var other = shapes[step.Other!.Value];
                var broadcast = new int[Math.Max(shape.Length, other.Length)];
                for (int axis = 1; axis <= broadcast.Length; axis++)
                {
                    int left = axis <= shape.Length ? shape[^axis] : 1;
                    int right = axis <= other.Length ? other[^axis] : 1;
                    if (left != right && left != 1 && right != 1)
                        throw new InvalidDataException("Incompatible FX broadcast dimensions.");
                    broadcast[^axis] = Math.Max(left, right);
                }
                shape = broadcast;
            }
            if (step.Op is FxOp.Sum or FxOp.Mean) shape = [];
            FxTensor.ByteCount(FxElementType.Float32, shape);
            shapes[inputs.Length + i] = shape;
        }
        return shapes;
    }

    internal void CheckResults(int[][] shapes, IReadOnlyList<FxTensor> outputs)
    {
        if (outputs.Count != Region.Outputs.Count) throw Invalid();
        int remaining = FxTensor.MaximumBytes;
        for (int i = 0; i < outputs.Count; i++)
        {
            var slot = Region.Outputs[i];
            var expected = Region.Steps[slot - Region.InputCount].Op == FxOp.Greater
                ? FxElementType.Bool : FxElementType.Float32;
            var tensor = outputs[i];
            tensor.Validate();
            if (tensor.Type != expected || !tensor.Shape.AsSpan().SequenceEqual(shapes[slot]) ||
                tensor.Data.Length > remaining) throw Invalid();
            remaining -= tensor.Data.Length;
        }
        static InvalidDataException Invalid() => new("Unexpected FX result shape or dtype.");
    }
}

/// <summary>Inspect live FX identities. Never execute GraphModule.forward or use a replay of the trace.</summary>
internal static class FxCompiler
{
    internal static FxPlan Read(Frame frame, int id, nint module)
    {
        var operators = frame.Import("operator");
        var greater = frame.Attr(operators, "gt");
        var multiply = frame.Attr(operators, "mul");
        var builtins = frame.Import("builtins");
        var integers = frame.Attr(builtins, "int");
        var slots = new Dictionary<nint, int>();
        var inputs = new List<int>();
        var steps = new List<FxStep>();
        int parameter = 0;
        FxPlan? plan = null;
        foreach (var node in frame.Items(frame.Attr(frame.Attr(module, "graph"), "nodes"), 256))
        {
            if (plan != null || Count(frame.Attr(node, "kwargs")) != 0) throw Unsupported();
            string op = Name(frame.Attr(node, "op"));
            if (op == "placeholder")
            {
                if (steps.Count != 0) throw Unsupported();
                // Dynamic FX graphs can have unused symbolic size arguments.
                if (Count(frame.Attr(node, "users")) > 0)
                {
                    slots.Add(node, inputs.Count);
                    inputs.Add(parameter);
                }
                parameter++;
                continue;
            }

            var args = frame.Attr(node, "args");
            var count = Count(args);
            if (op == "output")
            {
                if (count != 1 || steps.Count == 0) throw Unsupported();
                var result = frame.Item(args, 0);
                bool tuple = frame.Type(result) == frame.Attr(builtins, "tuple");
                int[] outputs = tuple ? frame.Items(result, 64).Select(Slot).ToArray() : [Slot(result)];
                if (outputs.Length == 0 || outputs.Any(index => index < inputs.Count) ||
                    outputs.Distinct().Count() != outputs.Length) throw Unsupported();
                plan = new(new FxRegion(id, inputs.Count, steps.AsReadOnly(), Array.AsReadOnly(outputs)),
                    parameter, inputs.ToArray(), tuple);
                continue;
            }
            var target = frame.Attr(node, "target");
            if (count < 1) throw Unsupported();
            var first = Numeric(frame.Item(args, 0));
            FxStep step;
            if (op == "call_method" && count == 1)
            {
                step = new(Name(target) switch
                {
                    "sum" => FxOp.Sum,
                    "sin" => FxOp.Sin,
                    "square" => FxOp.Square,
                    "mean" => FxOp.Mean,
                    _ => throw Unsupported()
                }, first);
            }
            else if (op == "call_function" && count == 2 && target == multiply)
                step = new(FxOp.Multiply, first, Numeric(frame.Item(args, 1)));
            else if (op == "call_function" && count == 2 && target == greater)
            {
                var literal = frame.Item(args, 1);
                if (frame.Type(literal) != integers) throw Unsupported();
                int value = Int32(literal);
                if (value is < -16_777_216 or > 16_777_216) throw Unsupported();
                step = new(FxOp.Greater, first, Scalar: value);
            }
            else throw Unsupported();
            slots.Add(node, inputs.Count + steps.Count);
            steps.Add(step);
        }
        return plan ?? throw Unsupported();

        int Slot(nint value) => slots.TryGetValue(value, out var slot) ? slot : throw Unsupported();
        int Numeric(nint value)
        {
            int slot = Slot(value);
            return slot >= inputs.Count && steps[slot - inputs.Count].Op == FxOp.Greater
                ? throw Unsupported() : slot;
        }
        static NotSupportedException Unsupported() => new("Unsupported FX operation, value or side effect.");
    }
}
