using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.PyTorch;

namespace InfiniteGPU.PythonBridgeTests;

internal static partial class AtenChecks
{
    private static void ExerciseStatistics(IRegionExecutor executor, LibrarySchema schema, OperationKind kind)
    {
        bool logical = kind is OperationKind.ReduceAll or OperationKind.ReduceAny;
        var pure = schema.WritesState ? AtenOperations.FunctionalEquivalent(schema)! : schema;
        bool reduceRow = pure.Attributes.Any(a => a.Name == "dim");
        AtenArguments attributes = !reduceRow ? new() :
            logical && pure.Overload == "dim" ? new(new AtenInteger("dim", -1)) : new(new AtenIntegers("dim", [-1]));
        var source = logical ? new FxTensor(FxElementType.Bool, [2, 3], [0, 0, 0, 1, 0, 1]) :
            new FxTensor(FxElementType.Float32, [2, 3], MemoryMarshal.AsBytes(new float[] { 1, 2, 3, 5, 6, 7 }.AsSpan()).ToArray());
        var prior = new FxStep(FxOp.Aten, 0, Call: new(pure.Name, pure.Overload, [0], attributes));
        var write = new FxStep(FxOp.Aten, 0, Call: new(schema.Name, schema.Overload, [0, 1], attributes));
        bool pair = schema.Outputs.Length == 2;
        var region = schema.WritesState ? new FxRegion(0, 1, [prior, write, Clone(2)], [3]) :
            pair ? new FxRegion(0, 1, [prior, prior with { Call = prior.Call! with { Output = 1 } }], [1, 2]) :
            new FxRegion(0, 1, [prior], [1]);
        var binding = FxBinding.ForExecution(region, [source], 4096, false, default);
        if (binding.Program.Steps.Length != (schema.WritesState || pair ? 2 : 1) ||
            !ReferenceEquals(binding.Program.Steps[0].Contract?.Schema, schema) ||
            binding.Program.Steps[0].Operation is not StatisticalReduction { ReturnMean: false } reduction || reduction.Kind != kind)
            throw new InvalidDataException("A statistical reduction lost its source identity.");
        var outputs = new FxRegionExecutor(executor, default, 4096).Execute(region, [source], default);
        var result = outputs[0];
        if (outputs.Count != schema.Outputs.Length) throw new InvalidDataException("Incorrect statistics arity.");
        if (pair)
        {
            ReadOnlySpan<float> mean = reduceRow ? [2, 6] : [4];
            var projection = binding.Program.Steps[1];
            if (!ReferenceEquals(projection.Contract?.Schema, schema) ||
                projection.Operation is not StatisticalReduction { ReturnMean: true } moment || moment.Kind != kind ||
                outputs[1].Type != FxElementType.Float32 || !outputs[1].Shape.SequenceEqual(result.Shape) ||
                !mean.SequenceEqual(MemoryMarshal.Cast<byte, float>(outputs[1].Data)))
                throw new InvalidDataException("Incorrect reduced mean or secondary source contract.");
        }
        if (reduceRow ? result.Shape is not [2] : result.Shape.Length != 0)
            throw new InvalidDataException("Incorrect statistics output shape.");
        if (logical)
        {
            byte any = kind == OperationKind.ReduceAny ? (byte)1 : (byte)0;
            byte[] expected = reduceRow ? [0, any] : [any];
            if (result.Type != FxElementType.Bool || !result.Data.SequenceEqual(expected))
                throw new InvalidDataException("Incorrect logical reduction.");
            return;
        }
        float[] numbers = kind switch
        {
            OperationKind.NaNSum => [6, 18],
            OperationKind.NaNMean => [2, 6],
            OperationKind.StandardDeviation when !reduceRow => [MathF.Sqrt(5.6f)],
            OperationKind.Variance when !reduceRow => [5.6f],
            _ => [1, 1]
        };
        var actual = MemoryMarshal.Cast<byte, float>(result.Data);
        if (result.Type != FxElementType.Float32 || actual.Length != numbers.Length)
            throw new InvalidDataException("Incorrect statistical result layout.");
        for (int i = 0; i < actual.Length; ++i)
            if (!(MathF.Abs(actual[i] - numbers[i]) < 1e-6f))
                throw new InvalidDataException("Incorrect statistical result.");
    }

    private static void RejectInvalidStatistics()
    {
        var x = new FxTensor(FxElementType.Float32, [2, 3], new byte[24]);
        var spread = new FxStep(FxOp.Aten, 0, Call: new("std_mean", "", [0], new()));
        var mean = spread with { Call = spread.Call! with { Output = 1 } };
        var moments = new FxRegion(0, 1, [spread, mean], [1, 2]);
        Reject(moments, [x], true);
        Reject(moments with { Steps = [spread, mean with { Call = mean.Call! with { Output = 2 } }] }, [x]);
        foreach (float invalid in new[] { float.NaN, float.PositiveInfinity, float.NegativeInfinity, -0f })
        {
            var data = x.Data.ToArray();
            BitConverter.TryWriteBytes(data.AsSpan(20), invalid);
            Reject(moments, [new(FxElementType.Float32, [2, 3], data)]);
        }
        var old = new FxStep(FxOp.Aten, 0, Call: new("nansum", "", [0], new()));
        var write = new FxStep(FxOp.Aten, 0, Call: new("nanmean", "out", [0, 1], new()));
        var good = new FxRegion(0, 1, [old, write, Clone(2)], [3]);
        Reject(good, [x], true);
        Reject(new(0, 1, [old], [1]), [x], true);
        Reject(new(0, 2, [write, Clone(2)], [3]), [x, new(FxElementType.Float32, [], new byte[4])]);
        Reject(good with { Steps = [new(FxOp.Aten, 0, Call: new("all", "", [0], new())), write, Clone(2)] }, [x]);
        Reject(good with { Steps = [new(FxOp.Aten, 0, Call: new("nansum", "", [0],
            new(new AtenIntegers("dim", [1])))), write, Clone(2)] }, [x]);
        Reject(good with { Outputs = [1, 3] }, [x]);
        Reject(good with { Outputs = [2, 3] }, [x]);
        Reject(good with { Steps = [old, write, Clone(2), Clone(1)], Outputs = [3, 4] }, [x]);

        static void Reject(FxRegion region, FxTensor[] inputs, bool training = false)
        {
            try { _ = FxBinding.ForExecution(region, inputs, 4096, training, default); }
            catch (Exception e) when (e is NotSupportedException or InvalidDataException) { return; }
            throw new InvalidDataException("An unsafe statistical write or training reduction was admitted.");
        }
    }
}
