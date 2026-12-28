using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.Runtime;
using Xunit;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class CuSparseLtSearchTests
{
    [Fact]
    public void CpuExecutionNeverReturnsAnAlgorithmAndUnsupportedQueryOptionsAreRejected()
    {
        var compress = AtenOperations.Resolve("_cslt_compress", "")!;
        var search = AtenOperations.Resolve("_cslt_sparse_mm_search", "")!;
        var type = new AtenType("out_dtype", ScalarType.Int32);
        var region = new Region([new(ScalarType.Int8, [32,64]), new(ScalarType.Int8, [64,16])],
            [new(new MatrixRoutine(MatrixFunction.PairedStructuredProduct), [0,1])], [2], 1 << 20);
        CuSparseLtSelection? Run(AtenArguments options, ExecutionPolicy policy, CancellationToken token = default) =>
            AtenOperations.SearchStructuredPair(compress, search, options, new ManagedCpu(null, false), policy, region,
                new sbyte[2048], new sbyte[1024], token);
        Assert.Null(Run(new(type), new(null, true)));
        Assert.Null(Run(new(type), default));
        Assert.Throws<NotSupportedException>(() => Run(new(type, new AtenFlag("transpose_result", true)), new(null, true)));
        Assert.Throws<OperationCanceledException>(() => Run(new(type), new(null, true), new(true)));
        Assert.Throws<InvalidDataException>(() => ManagedLinearAlgebra.ValidateStructured(new sbyte[64], default));
        Assert.Null(AtenOperations.Kind(search));
    }
}

