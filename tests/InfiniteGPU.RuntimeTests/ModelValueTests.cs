using System.Collections.Immutable;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.Runtime;
using Xunit;
using C = InfiniteGPU.Compute.Operators.CollectionFunction;
using F = InfiniteGPU.Compute.Operators.TextFunction;

namespace InfiniteGPU.RuntimeTests;

public sealed class ModelValueTests
{
    [Theory]
    [InlineData(-1L, "dcba")]
    [InlineData(-2L, "db")]
    [InlineData(long.MinValue, "d")]
    [InlineData(long.MaxValue, "a")]
    public void TextAndListShareTheSameSliceRules(long step, string expected)
    {
        var list = new CollectionValue([.. "abcd".Select(c => new ModelElement(c.ToString()))]);
        var result = CollectionMath.Evaluate(new(C.ListSlice, ScalarType.String),
            [list, default, default, Number(step)]);
        Assert.Equal(expected, string.Concat(result.Value.Items.Select(x => x.Text)));
        Assert.Equal(expected, TextMath.Evaluate(F.Slice, [new("abcd"), default, default, new(step)]).Text);
        Assert.Equal("abcd", string.Concat(list.Items.Select(x => x.Text)));
    }

    [Fact]
    public void InvalidTypesAndLengthsAreRejectedBeforeEvaluation()
    {
        var append = AtenOperations.Resolve("append", "t")!;
        var split = AtenOperations.Resolve("split", "str")!;
        var list = new CollectionValue([Element(1)]);
        Assert.Throws<NotSupportedException>(() => AtenOperations.BindCollection(append, [list]));
        Assert.Throws<NotSupportedException>(() => AtenOperations.BindCollection(append,
            [list, new CollectionValue(new ModelElement("1"))]));
        Assert.Throws<NotSupportedException>(() => AtenOperations.BindText(split, [new("abc"), new(5L), new(1L)]));
        Assert.Throws<NotSupportedException>(() => CollectionMath.Evaluate(new(C.ListRepeatRight, ScalarType.Int64), [Number(1)]));
        Assert.Throws<NotSupportedException>(() => CollectionMath.Evaluate(new(C.ListLength, ScalarType.Int64), [list, list]));
        Assert.Throws<NotSupportedException>(() => CollectionMath.Evaluate(new(C.ListSlice, ScalarType.Int64),
            [list, default, default, Number(0)]));
        Assert.Throws<NotSupportedException>(() => TextMath.Evaluate(F.Slice, [new("abc"), default, default, new(0L)]));
        Assert.Throws<NotSupportedException>(() => new ModelElement(new ScalarValue(double.NaN)));
        Assert.Throws<NotSupportedException>(() => new CollectionValue([Element(1), new ModelElement("1")]));
    }

    [Fact]
    public void EnforceAggregateLimitsEvenWhenIndividualItemsFit()
    {
        string full = new('x', TextValue.MaximumCharacters);
        var text = new TextValue(full);
        var pair = new TextValue(["a", "b"]);
        Assert.Throws<NotSupportedException>(() => new TextValue("bad\0value"));
        Assert.Throws<NotSupportedException>(() => new TextValue("é"));
        Assert.Throws<NotSupportedException>(() => TextMath.Evaluate(F.Concat, [text, new("y")]));
        Assert.Throws<NotSupportedException>(() => TextMath.Evaluate(F.Join, [text, pair]));
        Assert.Throws<NotSupportedException>(() => TextMath.Evaluate(F.Replace,
            [new("aab"), new("a"), text, new(-1L)]));
        Assert.Throws<NotSupportedException>(() => new CollectionValue([new ModelElement(full), new ModelElement("y")]));
        var values = new CollectionValue([.. Enumerable.Repeat(Element(1), CollectionValue.Limit)]);
        Assert.Throws<NotSupportedException>(() => CollectionMath.Evaluate(new(C.ListRepeat, ScalarType.Int64),
            [values, Number(long.MaxValue)]));
        Assert.Throws<NotSupportedException>(() => CollectionMath.Evaluate(new(C.ListConcat, ScalarType.Int64),
            [values, values]));
        var empty = new CollectionValue(ImmutableArray<ModelElement>.Empty);
        Assert.Empty(CollectionMath.Evaluate(new(C.ListRepeat, ScalarType.Int64),
            [empty, Number(long.MaxValue)]).Value.Items);
    }

    [Fact]
    public void MapCreationCollapsesDuplicateEntriesWithoutChangingKeyOrderOrInput()
    {
        ModelEntry one = new(Element(7), new ModelElement("one"));
        ModelEntry two = new(Element(5), new ModelElement("two"));
        ModelEntry last = new(Element(7), new ModelElement("three"));
        var source = new CollectionValue(CollectionKind.Entries, [one, two, last]);
        Assert.Throws<NotSupportedException>(() => new CollectionValue(CollectionKind.Map, source.Entries));
        var map = CollectionMath.Evaluate(new(C.MapCreate, ScalarType.Int64), [source]).Value;
        Assert.Equal([last, two], map.Entries.ToArray());
        var result = CollectionMath.Evaluate(new(C.MapPopItem, ScalarType.Int64), [map]);
        Assert.Equal(two, Assert.Single(result.Updated!.Value.Entries));
        Assert.Equal(last, Assert.Single(result.Value.Entries));
        Assert.Equal([last, two], map.Entries.ToArray());
        Assert.Equal([one, two, last], source.Entries.ToArray());
    }

    private static CollectionValue Number(long value) => new(Element(value));
    private static ModelElement Element(long value) => new(new ScalarValue(value));
}
