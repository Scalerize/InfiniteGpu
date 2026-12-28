using InfiniteGPU.Compute.Operators;
using Xunit;

namespace InfiniteGPU.RuntimeTests;

public sealed class PendingSignatureTests
{
    private static OperationContract Torch(string name) =>
        OperationCatalog.Standard.Aten(LibrarySchemas.Standard.TorchVersion, "aten." + name)!;

    [Theory]
    [InlineData("cummax", "out", "", 2)]
    [InlineData("cummax", "dimname_out", "dimname", 2)]
    [InlineData("_native_batch_norm_legit", "no_stats_out", "no_stats", 3)]
    [InlineData("linalg_lstsq", "out", "", 4)]
    public void DestinationAliasesMustBeUniqueAndDescribeEveryWrittenValue(
        string name, string output, string pure, int arity)
    {
        var target = Torch(name + "." + output);
        var original = Torch(pure == "" ? name : name + "." + pure);
        var outputSchema = target.Schema!;
        Assert.Equal(arity, outputSchema.Outputs.Length);
        Assert.True(SignatureReview.SameOperands(outputSchema, original.Schema!));
        var review = Classify(target, original)[target.Id];
        Assert.Equal(SignatureReview.Variant, review.Decision);
        Assert.Same(original, review.Reference);
        Assert.Contains(ConversionCheck.Inspect(outputSchema), p => p.Title == "Destinations multiples");

        var duplicate = outputSchema.Outputs.ToArray();
        duplicate[^1] = duplicate[^1] with { Alias = duplicate[0].Alias };
        Assert.False(SignatureReview.SameOperands(outputSchema with { Outputs = duplicate }, original.Schema!));
        var exchanged = outputSchema.Inputs.ToArray();
        (exchanged[^1], exchanged[^2]) = (exchanged[^2], exchanged[^1]);
        Assert.False(SignatureReview.SameOperands(outputSchema with { Inputs = exchanged }, original.Schema!));
        var renamed = outputSchema with { Signature = outputSchema.Signature!.Replace("Tensor(a!)", "Tensor(q!)",
            StringComparison.Ordinal) };
        Assert.False(SignatureReview.SameOperands(renamed, original.Schema!));
    }

    [Fact]
    public void RunningStatisticsAndOtherSideEffectsAreNotDestinationAliases()
    {
        var stats = Torch("_native_batch_norm_legit.out");
        var amp = Torch("_amp_update_scale.out");
        var reviews = Classify(stats, amp);
        Assert.All(reviews.Values, review => Assert.Null(review.Reference));
        var mutable = Assert.Single(ConversionCheck.Inspect(stats.Schema!), p => p.Title == "Écriture hors destination");
        Assert.Contains("running_var", mutable.Evidence);
        Assert.Contains("running_mean", mutable.Evidence);
        Assert.False(SignatureReview.SameOperands(amp.Schema!, Torch("_amp_update_scale").Schema!));
    }

    [Fact]
    public void OnlySignatureEvidenceCanClassifyControlFlowSourcesAndExplicitOptions()
    {
        var source = Torch("rand.generator");
        var written = Torch("rand.generator_out");
        var random = OperationCatalog.Standard.Onnx(new("", "RandomUniform", 22))!;
        var conditional = OperationCatalog.Standard.Onnx(new("", "If", 19))!;
        var sequence = OperationCatalog.Standard.Onnx(new("", "SequenceEmpty", 11))!;
        var scalar = Torch("atan2.float");
        var reviews = Classify(source, written, random, conditional, sequence, scalar);
        foreach (var item in new[] { source, written, random })
        {
            Assert.Equal(SignatureReview.Source, reviews[item.Id].Decision);
            Assert.Contains(ConversionCheck.Inspect(item.Schema!), c => c.Title == "Générateur ou graine");
        }
        Assert.Equal(SignatureReview.Graph, reviews[conditional.Id].Decision);
        Assert.Equal(SignatureReview.Excluded, reviews[sequence.Id].Decision);
        Assert.Equal(SignatureReview.Excluded, reviews[scalar.Id].Decision);
        Assert.Contains(ConversionCheck.Inspect(source.Schema!), c => c.Title == "Appareil indiqué");
        Assert.Contains(ConversionCheck.Inspect(Torch("cummax.dimname").Schema!), c => c.Title == "Noms de dimensions");
        Assert.DoesNotContain(ConversionCheck.Inspect(Torch("cummax").Schema!), c => c.Title == "Noms de dimensions");
        Assert.DoesNotContain(ConversionCheck.Inspect(Torch("rand").Schema!), c => c.Title == "Générateur ou graine");
    }

    private static IReadOnlyDictionary<OperationSignature, SignatureReview> Classify(params OperationContract[] selected) =>
        SignatureReview.Classify([.. selected.Select(c => new PendingSignature(c, "", "", ""))],
            OperationCatalog.Standard.Enumerate());
}
