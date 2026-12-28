using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.Runtime;
using Xunit;

namespace InfiniteGPU.RuntimeTests;

public sealed class TensorAssertionTests
{
    private static byte[] I(params int[] data) => MemoryMarshal.AsBytes(data.AsSpan()).ToArray();

    [Fact]
    public void MetadataValidationChecksOrderedAxesDtypeDeviceAndLayoutWithoutReadingElements()
    {
        var source = new TensorMetadata(new(ScalarType.Float32, [2, 3]), [1, 2], 0);
        var schema = AtenOperations.Resolve("_assert_tensor_metadata", "")!;
        void Check(params AtenArgument[] args) =>
            AtenOperations.ValidateTensors(schema, new(args), [source], [], default);
        Check(new AtenIntegers("size", [2, 3]), new AtenIntegers("stride", [1, 2]),
            new AtenText("device", "cpu"), new AtenText("layout", "strided"), new AtenType("dtype", ScalarType.Float32));
        Check(new AtenNone("size"), new AtenNone("stride"), new AtenNone("dtype"));
        Assert.Throws<InvalidDataException>(() => Check(new AtenIntegers("size", [3, 2])));
        Assert.Throws<InvalidDataException>(() => Check(new AtenIntegers("stride", [3, 1])));
        Assert.Throws<InvalidDataException>(() => Check(new AtenType("dtype", ScalarType.Int32)));
        Assert.Throws<InvalidDataException>(() => Check(new AtenText("device", "cuda")));
        Assert.Throws<InvalidDataException>(() => Check(new AtenText("layout", "sparse_csr")));
    }

    [Fact]
    public void ADependencyMustBeDenseAndIndependentOfTheCheckedCondition()
    {
        var schema = AtenOperations.Resolve("_functional_assert_async", "msg")!;
        var spec = new TensorSpec(ScalarType.Float32, [2, 3]);
        var value = new TensorMetadata(spec, [3, 1], 0);
        void Check(float flag, TensorMetadata dependency)
        {
            var condition = new TensorMetadata(new(ScalarType.Float32, [1]), [1], 0,
                false, null, element: BitConverter.GetBytes(flag));
            AtenOperations.ValidateTensors(schema, new(new AtenText("assert_msg", "fixture")),
                [condition, dependency], [], default);
        }
        Check(-1, value);
        Assert.Throws<InvalidDataException>(() => Check(0, value));
        Assert.Throws<InvalidDataException>(() => Check(1, new(spec, [1, 2], 0)));
        Assert.Throws<InvalidDataException>(() => Check(1, new(spec, [3, 1], 1)));
        Assert.Throws<InvalidDataException>(() => Check(1, new(new(ScalarType.Int32, [1]), [1], 0)));
    }

    [Theory]
    [InlineData("_functional_sym_constrain_range", false)]
    [InlineData("_functional_sym_constrain_range_for_size", true)]
    public void FunctionalRangeChecksUseTheSameInclusiveBoundsAsScalarGuards(string name, bool forSize)
    {
        var schema = AtenOperations.Resolve(name, "")!;
        var dependency = new TensorMetadata(new(ScalarType.Float32, [1]), [1], 0);
        void Check(long value, long maximum)
        {
            var args = new AtenArguments(new AtenInteger("size", value), new AtenNone("min"),
                new AtenInteger("max", maximum));
            AtenOperations.ValidateTensors(schema, args, [dependency], [], default);
        }
        Check(0, 3);
        Check(3, 3);
        Assert.Throws<InvalidDataException>(() => Check(4, 3));
        if (forSize)
        {
            Assert.Throws<InvalidDataException>(() => Check(-1, 3));
            Assert.Throws<InvalidDataException>(() => Check(1, 2));
        }
        else Check(long.MinValue, 2);
    }

    [Fact]
    public void CompressedMetadataAndPointerLengthsAreConsistentWithoutReadingTheValues()
    {
        var index = new TensorMetadata(new(ScalarType.Int32, [3]), [1], 0);
        var values = new TensorMetadata(new(ScalarType.Float32, [3, 2, 2]), [4, 2, 1], 0);
        void Validate(byte[] offsets, byte[] minors) =>
            TensorAssertions.CheckSparse([index, index, values], [offsets, minors], SparseStorage.Bsc,
                6, 4, false, null, default);
        Validate(I(0, 1, 3), I(0, 0, 2));
        Assert.Throws<InvalidDataException>(() => Validate(I(0, 1, 3), I(0, 0, 0)));
        Assert.Throws<InvalidDataException>(() => Validate(I(0, 1, 3), I(0, 2, 1)));
        Assert.Throws<InvalidDataException>(() => Validate(I(0, 1, 3), I(0, 0, 3)));
        Assert.Throws<InvalidDataException>(() => Validate(I(0, 4, 3), I(0, 0, 2)));
        Assert.Throws<InvalidDataException>(() => Validate(I(0, 1, 3), I(0, 0)));
        Assert.Throws<InvalidDataException>(() => TensorAssertions.CheckSparse(
            [index, index, values], [I(0, 1, 3), I(0, 0, 2)], SparseStorage.Bsc, 5, 4, false, null, default));
    }

    [Fact]
    public void CompressedIndicesRequireExactDimensionsAndCount()
    {
        var index = new TensorMetadata(new(ScalarType.Int32, [3]), [1], 0);
        void Check(int rows, int columns, int entries) =>
            TensorAssertions.CheckSparse([index, index], [I(0, 1, 3), I(0, 0, 2)], SparseStorage.Csc,
                rows, columns, false, entries, default);
        Check(3, 2, 3);
        Assert.Throws<InvalidDataException>(() => Check(3, 3, 3));
        Assert.Throws<InvalidDataException>(() => Check(2, 2, 3));
        Assert.Throws<InvalidDataException>(() => Check(3, 2, 2));
    }

    [Fact]
    public void CoalescedClaimsRequireOrderedAndUniqueCoordinates()
    {
        var indices = new TensorMetadata(new(ScalarType.Int64, [2, 3]), [3, 1], 0);
        var values = new TensorMetadata(new(ScalarType.Float32, [3]), [1], 0);
        void Check(bool ordered, params long[] xy) =>
            TensorAssertions.CheckSparse([indices, values], [MemoryMarshal.AsBytes(xy.AsSpan()).ToArray()],
                SparseStorage.Coo, 2, 3, ordered, null, default);
        Check(true, 0, 0, 1, 0, 1, 2);
        Check(false, 0, 0, 1, 1, 1, 2);
        Assert.Throws<InvalidDataException>(() => Check(true, 0, 0, 1, 1, 1, 2));
        Assert.Throws<InvalidDataException>(() => Check(false, 0, 0, 1, -1, 1, 2));
        Assert.Throws<InvalidDataException>(() => Check(false, 0, 0, 1, 0, 1, long.MaxValue));
    }

    [Fact]
    public void LinearStatusChecksAllElementsAndRejectsOversizedOrNoncontiguousInputs()
    {
        var spec = new TensorMetadata(new(ScalarType.Int32, [3]), [1], 0);
        TensorAssertions.CheckInfo([spec], [I(0, 0, 0)], false, default);
        Assert.Throws<InvalidDataException>(() => TensorAssertions.CheckInfo([spec], [I(0, 0, 0)], true, default));
        Assert.Throws<InvalidDataException>(() => TensorAssertions.CheckInfo([spec], [I(0, 0, -4)], false, default));
        Assert.Throws<InvalidDataException>(() => TensorAssertions.CheckInfo([spec], [I(0, 2, 0)], false, default));
        Assert.Throws<InvalidDataException>(() =>
            TensorAssertions.CheckInfo([new(spec.Specification, [2], 0)], [I(0, 0, 0)], false, default));
        int size = TensorPredicates.MaximumInputBytes / sizeof(int) + 1;
        var huge = new TensorMetadata(new(ScalarType.Int32, [size]), [1], 0);
        Assert.Throws<InvalidDataException>(() => TensorAssertions.CheckInfo(
            [huge], [new byte[huge.Specification.Bytes]], false, default));
        Assert.Throws<OperationCanceledException>(() => TensorAssertions.CheckInfo([spec], [I(0, 0, 0)], false, new(true)));
    }
}
