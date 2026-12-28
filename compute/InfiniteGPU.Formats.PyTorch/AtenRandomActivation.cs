using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.Formats.PyTorch;

public static partial class AtenOperations
{
    public static bool IsRandomActivation(string name) =>
        name is "rrelu_with_noise" or "rrelu_with_noise_" or "rrelu_with_noise_functional";

    public static bool DrawsSlopes(string name, AtenArguments args) =>
        IsRandomActivation(name) && args.Flag("training");

    private static AtenBinding RandomActivation(LibrarySchema schema, IReadOnlyList<TensorSpec> inputs,
        AtenArguments args, int output)
    {
        args.Validate(schema);
        bool draw = DrawsSlopes(schema.Name, args);
        if (inputs.Count != (draw ? 3 : 2) || inputs[0].Type != ScalarType.Float32 ||
            !inputs[0].Matches(inputs[1]) || (uint)output > 1 || args.Get("generator") is not (null or AtenNone))
            throw Unsupported();
        if (!draw)
            return output == 0 ? new(Activation(schema,OperationKind.LeakyRelu,args),[0],[],inputs[0])
                : new(new TensorOperation(OperationKind.Identity),[1],[],inputs[1]);
        double lower = args.Number("lower",1d/8), upper = args.Number("upper",1d/3);
        if ((float)lower != lower || upper != 1d/3 && (upper != (float)upper || (float)upper == 1f/3))
            throw Unsupported();
        var operation = new SampleTransform(output == 0 ? SampleLaw.RandomActivation : SampleLaw.RandomSlope,
            SampleInputs.Both, ScalarType.Float32,(float)lower,(float)upper);
        return new(operation, [0,1,2], [], RegionShapes.Infer(operation,[.. inputs]));
    }
}
