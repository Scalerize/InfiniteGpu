using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using Xunit;

namespace InfiniteGPU.RuntimeTests;

public sealed class NamedDimensionTests
{
    private static LibrarySchema Schema(string name, string overload = "") =>
        AtenOperations.Resolve(name, overload) ?? throw new InvalidDataException("Missing named overload.");

    [Fact]
    public void ReductionRebindsByNameAndKeepsUnitDimensions()
    {
        var schema = Schema("sum", "dim_DimnameList");
        var args = new AtenArguments(new AtenDimensionList("dim", ["C"]), new AtenFlag("keepdim", true));
        var first = DimensionBinding.Resolve(schema, new(["N", "C"], [2, 3]), args);
        var second = DimensionBinding.Resolve(schema, new(["C", "N"], [2, 3]), args);
        Assert.Same(Schema("sum", "dim_IntList"), first.Positional);
        Assert.Equal([1L], Assert.IsType<AtenIntegers>(first.Arguments.Values[0]).Values);
        Assert.Equal([0L], Assert.IsType<AtenIntegers>(second.Arguments.Values[0]).Values);
        Assert.Equal([2L, 1L], first.Result.Shape.ToArray());
        Assert.Equal([1L, 3L], second.Result.Shape.ToArray());
        Assert.Equal<string?[]>(["C", "N"], second.Result.Labels.ToArray());
    }

    [Fact]
    public void AlignmentCanReorderOrInsertAxesWithoutChangingTheSource()
    {
        var input = new DimensionNames(["N", "H", "C"], [2, 3, 5]);
        var plan = DimensionAlignment.To(input, ["C", "W"], 1);
        Assert.Equal<string?[]>(["C", "N", "H", "W"], plan.Result.Labels.ToArray());
        Assert.Equal([5L, 2L, 3L, 1L], plan.Result.Shape.ToArray());
        Assert.Equal([2L, 0L, 1L], plan.Permutation.ToArray());
        Assert.Equal([3], plan.Insertions.ToArray());
        Assert.Equal<string?[]>(["N", "H", "C"], input.Labels.ToArray());
        var sequence = DimensionAlignment.Together([new(["C"], [5]), input]);
        Assert.Equal([1L, 1L, 5L], sequence[0].Result.Shape.ToArray());
        Assert.Throws<InvalidDataException>(() => DimensionAlignment.Together([input, new(["C", "H"])]));
        Assert.Throws<InvalidDataException>(() => DimensionAlignment.To(input, ["H", "C"]));
        Assert.Throws<InvalidDataException>(() => DimensionAlignment.To(input, ["H"], 2));
    }

    [Fact]
    public void RankAndDuplicateChecksPrecedePositionalBinding()
    {
        Assert.Throws<InvalidDataException>(() => new DimensionNames(["a", "a"]));
        Assert.Throws<InvalidDataException>(() => new DimensionNames(["1x"]));
        Assert.Throws<InvalidDataException>(() => new DimensionNames(["a b"]));
        Assert.Throws<InvalidDataException>(() => new DimensionNames(["a"], [2, 3]));
        Assert.Throws<InvalidDataException>(() => new DimensionNames(new string?[9]));
        var names = new DimensionNames(["N", null, "C"], [2, 3, 4]);
        Assert.Throws<InvalidDataException>(() => names.Index(null));
        Assert.Throws<InvalidDataException>(() => names.Index("c"));
        Assert.Throws<InvalidDataException>(() => names.Unify(new(["H"]), true));
        Assert.Throws<InvalidDataException>(() => names.Unify(new(["C"]), false));
        var sum = Schema("sum", "dim_DimnameList");
        Assert.Throws<InvalidDataException>(() => DimensionBinding.Resolve(sum, names,
            new(new AtenDimensionList("dim", ["C", "C"]))));
        Assert.Throws<InvalidDataException>(() => DimensionBinding.Resolve(sum, names,
            new(new AtenDimensionList("dim", ["missing"]))));
        Assert.Throws<InvalidDataException>(() => DimensionBinding.Resolve(sum, names, new(new AtenInteger("dim", 2))));
        Assert.Throws<InvalidDataException>(() => DimensionBinding.Resolve(sum with { }, names,
            new(new AtenDimensionList("dim", ["C"]))));
        Assert.Throws<InvalidDataException>(() => DimensionBinding.Resolve(Schema("flatten", "DimnameList"), names,
            new(new AtenDimensionList("dims", ["N", "C"]), new AtenText("out_dim", "T"))));
        Assert.Throws<InvalidDataException>(() => DimensionBinding.Resolve(Schema("refine_names"), names,
            new(new AtenDimensionList("names", ["H", null, "C"]))));
        var anonymous = DimensionBinding.Resolve(Schema("rename"), names, new(new AtenNone("names")));
        Assert.False(anonymous.Result.Named);
        Assert.Equal(names.Shape.ToArray(), anonymous.Result.Shape.ToArray());
    }
}
