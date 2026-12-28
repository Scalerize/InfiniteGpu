using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.Formats.PyTorch;

public static partial class AtenOperations
{
    private static AtenBinding PrecisionCall(LibrarySchema schema, IReadOnlyList<TensorSpec> inputs,
        AtenArguments args)
    {
        if (args.Flag("non_blocking") || args.Get("memory_format") is not (null or AtenNone))
            throw Unsupported();
        DoubleArithmetic operation = (schema.Name, schema.Overload) switch
        {
            ("clone", "") => new(DoubleFunction.Copy),
            ("_cast_Double", "") => new(DoubleFunction.Convert),
            ("float_power", "Tensor_Tensor") => new(DoubleFunction.Power),
            ("float_power", "Scalar") => new(DoubleFunction.Base, Scalar("self")),
            ("float_power", "Tensor_Scalar") => new(DoubleFunction.Exponent, Scalar("exponent")),
            _ => throw Unsupported()
        };
        return new(operation, [.. Enumerable.Range(0, inputs.Count)], [], RegionShapes.Infer(operation, [.. inputs]));

        double Scalar(string name) => args.Get(name) switch
        {
            AtenNumber real => real.Value,
            AtenInteger integer when integer.Value is >= -9007199254740992 and <= 9007199254740992 => integer.Value,
            _ => throw Unsupported()
        };
    }
}
