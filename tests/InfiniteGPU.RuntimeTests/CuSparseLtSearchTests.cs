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

    [Fact]
    public void SearchUsesOnlyTheBoundDeviceAndItsPrivateWorkspace()
    {
        var backend = new RecordingBackend();
        var pair = new Region([new(ScalarType.Int8, [32, 64]), new(ScalarType.Int8, [64, 16])],
            [new(new MatrixRoutine(MatrixFunction.PairedStructuredProduct), [0, 1])], [2], 1 << 20);
        var left = new sbyte[2048];
        var right = new sbyte[1024];
        for (int i = 0; i < left.Length; i += 4) (left[i], left[i + 3]) = (-3, 5);
        CuSparseLtSelection? Search() => AtenOperations.SearchStructuredPair(
            AtenOperations.Resolve("_cslt_compress", "")!, AtenOperations.Resolve("_cslt_sparse_mm_search", "")!,
            new(new AtenType("out_dtype", ScalarType.Int32)), backend, new(null, true), pair, left, right, default);

        backend.Reservation = pair.TensorBytes;
        Assert.Null(Search());
        backend.Reservation = pair.TensorBudget + 1;
        Assert.Null(Search());
        Assert.Empty(backend.Requests);
        backend.Reservation = pair.TensorBytes + 4096;
        Assert.Equal(backend.Response, Search());
        Assert.Equal(new CuSparseLtProblem(32, 64, 16, backend.Reservation), Assert.Single(backend.Requests));

        // A provider cannot carry over measurements from another GPU or exceed the grant.
        var valid = backend.Response;
        foreach (var invalid in new[]
        {
            valid with { Device = backend.Target with { Index = 1 } },
            valid with { AlgorithmId = valid.AlgorithmLimit },
            valid with { PeakBytes = backend.Reservation + 1 },
            valid with { SearchElapsed = TimeSpan.Zero }
        })
        {
            backend.Response = invalid;
            Assert.Throws<InvalidDataException>(() => Search());
        }
        backend.Response = valid;
        int calls = backend.Requests.Count;
        left[^1] = 0;
        Assert.Throws<InvalidDataException>(() => Search());
        Assert.Equal(calls, backend.Requests.Count);
    }

    // Contract double only. No driver execution or hardware placement is inferred.
    private sealed class RecordingBackend : ICuSparseLtBackend
    {
        public ExecutionTarget Target => new(Processor.Gpu, "Test");
        public long Reservation { get; set; }
        public List<CuSparseLtProblem> Requests { get; } = [];
        public CuSparseLtSelection Response { get; set; } = new(new(Processor.Gpu, "Test"),
            new Version(0, 5, 2), 3, 4, 1, -1, 8192, TimeSpan.FromMilliseconds(1));
        public long RequiredBytes(Region region) => Reservation;
        public ICompiledRegion Compile(Region region, CancellationToken cancellation) =>
            throw new InvalidOperationException("The search must not dispatch a region.");

        public CuSparseLtSelection SearchInt8(CuSparseLtProblem problem, ReadOnlySpan<sbyte> left,
            ReadOnlySpan<sbyte> right, CancellationToken cancellation)
        {
            Requests.Add(problem);
            return Response;
        }
    }
}

