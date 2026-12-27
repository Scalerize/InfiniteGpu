using System.Text.Json;
using InfiniteGPU.Desktop.Services;
using Xunit;

namespace InfiniteGPU.PartitionTests;

public sealed class CaptureDiagnosticTests
{
    private static CaptureDiagnostic Parse(string json, string code = "invalid_training")
    {
        using var input = JsonDocument.Parse(json);
        return CaptureDiagnostic.Read(input.RootElement, code);
    }

    [Fact]
    public void ReportsOnlyInstalledArgumentsAndIndicesFromTheSelectedRequest()
    {
        var signature = Parse("""{"version":1,"stage":"signature","required":["features"],"optional":["mask"]}""",
            "invalid_signature");
        Assert.Equal("features", Assert.Single(signature.Required!));
        Assert.Equal("mask", Assert.Single(signature.Optional!));
        Assert.DoesNotContain("private", signature.Describe("private"));
        const string positions = """{"version":1,"stage":"objective","invalidParameters":[0,3]}""";
        var issue = new CaptureIssue(Parse(positions), "invalid_training");
        Assert.Null(issue.ForParameterCount(3).InvalidParameters);
        Assert.Equal([0, 3], issue.ForParameterCount(4).InvalidParameters!);
        Assert.Throws<InvalidDataException>(() => Parse(positions, "unsupported_model"));
    }

    [Theory]
    [InlineData("""{"version":2,"stage":"processor"}""")]
    [InlineData("""{"version":1,"stage":"unknown"}""")]
    [InlineData("""{"version":1,"stage":"capture","required":["x"],"optional":[]}""")]
    [InlineData("""{"version":1,"stage":"signature","required":["x"]}""")]
    [InlineData("""{"version":1,"stage":"signature","required":[],"optional":[]}""")]
    [InlineData("""{"version":1,"stage":"signature","required":["../x"],"optional":[]}""")]
    [InlineData("""{"version":1,"stage":"signature","required":["x"],"optional":["x"]}""")]
    [InlineData("""{"version":1,"stage":"objective","invalidParameters":[2,1]}""")]
    [InlineData("""{"version":1,"stage":"objective","invalidParameters":[0,0]}""")]
    [InlineData("""{"version":1,"stage":"objective","invalidParameters":[1023]}""")]
    [InlineData("""{"version":1,"stage":"objective","invalidParameters":[-1]}""")]
    public void InvalidReportsDoNotCrossTheWorkerBoundary(string json) =>
        Assert.Throws<InvalidDataException>(() => Parse(json));

    [Theory]
    [InlineData("""{"version":1,"stage":"processor","trace":"path"}""")]
    [InlineData("""{"version":1,"stage":"processor","stage":"signature"}""")]
    [InlineData("""{"version":"1","stage":"capture"}""")]
    [InlineData("""{"version":1,"stage":"objective","invalidParameters":["0"]}""")]
    public void RejectsUnknownAndAmbiguousFields(string json) =>
        Assert.Throws<JsonException>(() => Parse(json));
}
