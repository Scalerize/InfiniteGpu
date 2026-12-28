using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx.Graph;
using Onnx;
using Xunit;

namespace InfiniteGPU.RuntimeTests;

public sealed partial class ComposedOperatorTests
{
    private static IEnumerable<Example> TermFrequency(LibrarySchema schema)
    {
        foreach (bool single in new[] { false, true })
        foreach (string mode in new[] { "TF", "IDF", "TFIDF" })
        {
            var model = Model(schema, single ? 12 : 18);
            model.OpsetImport.RemoveAt(1);
            var graph = model.Graph;
            graph.Input.Add(single ? Port("x", 7, 5) : Port("x", 7, 3, 5));
            graph.Output.Add(single ? Port("y", 1, 4) : Port("y", 1, 3, 4));
            var source = graph.Node.Single();
            source.Input.Add("x");
            source.Output.Add("y");
            var rules = source.Attribute;
            rules.Add(Integer("max_gram_length", 2));
            rules.Add(Integer("min_gram_length", 1));
            rules.Add(Integer("max_skip_count", 1));
            rules.Add(Text("mode", mode));
            rules.Add(Indices("ngram_counts", 0, 2));
            rules.Add(Indices("ngram_indexes", 2, 0, 3, 1));
            rules.Add(Indices("pool_int64s", 1, 2, 1, 2, 2, 1));
            if (mode != "TF") rules.Add(Values("weights", .5f, 2, 1.5f, 3));
            long[] input = [1, 2, 1, 2, 2, 2, 3, 1, 3, 2, 3, 3, 3, 3, 3];
            // Coordinates correspond to 2, 2→1, 1, 1→2. The second sample contains
            // only pairs separated by a skipped token. The last sample is out of vocabulary.
            float[] expected = mode switch
            {
                "TF" => [3, 1, 2, 3, 2, 1, 1, 1, 0, 0, 0, 0],
                "IDF" => [.5f, 2, 1.5f, 3, .5f, 2, 1.5f, 3, 0, 0, 0, 0],
                _ => [1.5f, 2, 3, 9, 1, 2, 1.5f, 3, 0, 0, 0, 0]
            };
            yield return new(model, [Longs(single ? input[..5] : input)], [Floats(single ? expected[..4] : expected)]);
        }
    }

    [Theory]
    [InlineData("duplicate")]
    [InlineData("index")]
    [InlineData("offset")]
    [InlineData("skip")]
    [InlineData("size")]
    public void InvalidOrOversizedVocabulariesNeverBuildDenseMasks(string invalid)
    {
        var schema = LibrarySchemas.Standard.EnumerateSignatures().Single(s => s.Name == "TfIdfVectorizer");
        var source = TermFrequency(schema).First().Model;
        var a = source.Graph.Node[0].Attribute.ToDictionary(item => item.Name);
        switch (invalid)
        {
            case "duplicate": a["pool_int64s"].Ints[0] = 2; break;
            case "index": a["ngram_indexes"].Ints[0] = long.MaxValue; break;
            case "offset": a["ngram_counts"].Ints[1] = -1; break;
            case "skip": a["max_skip_count"].I = long.MaxValue; break;
            case "size": source.Graph.Input[0].Type.TensorType.Shape.Dim[0].DimValue = 2_000_000; break;
        }
        var actual = PortableKernels.Lower(source, default);
        Assert.Equal("TfIdfVectorizer", Assert.Single(actual.Graph.Node).OpType);
        Assert.Empty(actual.Graph.Initializer);
    }
}
