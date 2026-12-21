using System.Security.Cryptography;
using System.Text.Json;
using InfiniteGPU.Desktop.Services;
using InfiniteGPU.Desktop.Services.Inference;
using Xunit;

namespace InfiniteGPU.PartitionTests;

public sealed class OutputFormatTests
{
    [Fact]
    public async Task NamedAndNumericFormatsInlineSmallTypedValuesAndKeepActivationBinary()
    {
        using var api = new ArtifactLoopback();
        var tokenizer = new TokenizerService();
        long[] tokens = tokenizer.Encode(" Hello, café!");
        long[] values = [long.MinValue, 9007199254740993L];
        var settings = """
        {"inference":{"outputs":[
          {"tensorName":"words","payloadType":"Text"},
          {"tensorName":"values","payloadType":0},
          {"tensorName":"layer","payloadType":2,"fileFormat":"igt"}
        ]}}
        """;
        var results = await api.Outputs.ProcessOutputsAsync(Guid.NewGuid(), Guid.NewGuid(), settings,
            [new("words", "int64", [tokens.Length], tokens), new("values", "int64", [1, 2], values),
             new("layer", "int64", [2], values)], ArtifactLoopback.Token, default);
        var items = JsonSerializer.SerializeToElement(results);
        Assert.Equal("Text", items[0].GetProperty("payloadType").GetString());
        Assert.Equal(" Hello, café!", items[0].GetProperty("payload").GetString());
        Assert.Equal("Json", items[1].GetProperty("payloadType").GetString());
        Assert.False(items[1].TryGetProperty("fileUrl", out _));
        using var json = JsonDocument.Parse(items[1].GetProperty("payload").GetString()!);
        Assert.Equal("int64", json.RootElement.GetProperty("dtype").GetString());
        Assert.Equal(values, json.RootElement.GetProperty("data").EnumerateArray().Select(x => x.GetInt64()));
        Assert.Equal([1, 2], json.RootElement.GetProperty("shape").EnumerateArray().Select(x => x.GetInt32()));
        Assert.Equal("Binary", items[2].GetProperty("payloadType").GetString());
        Assert.Equal("igt", items[2].GetProperty("fileFormat").GetString());
        Assert.Equal(1, api.UploadCount);
    }

    [Fact]
    public async Task LargeJsonIsAHashCheckedJsonFileWithTheSameTypedPayload()
    {
        using var api = new ArtifactLoopback();
        var values = Enumerable.Range(0, 100000).Select(i => (ulong)i + (ulong)long.MaxValue).ToArray();
        var output = new OnnxInferenceOutput("y", "uint64", [100, 1000], values);
        const string settings = """{"inference":{"outputs":[{"tensorName":"y","payloadType":"Json"}]}}""";
        var results = await api.Outputs.ProcessOutputsAsync(Guid.NewGuid(), Guid.NewGuid(), settings, [output], ArtifactLoopback.Token, default);
        var item = JsonSerializer.SerializeToElement(Assert.Single(results));
        Assert.Equal("Json", item.GetProperty("payloadType").GetString());
        Assert.Equal("json", item.GetProperty("fileFormat").GetString());
        var json = JsonTensor.Encode(output, 4 * 1024 * 1024, default);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(json)), item.GetProperty("sha256").GetString());
        string bindings = JsonSerializer.Serialize(new { inference = new { bindings = results } });
        var recovered = Assert.Single(await api.Inputs.BuildNamedInputsAsync(bindings, default, ArtifactLoopback.Token));
        Assert.Equal(values, recovered.AsTensor<ulong>().ToArray());
        Assert.Equal([100, 1000], recovered.AsTensor<ulong>().Dimensions.ToArray());
        Assert.True(item.GetRawText().Length < 2048);
    }

    [Fact]
    public async Task NumericTextAndOversizedInlineRecordsStayUnderOneEnvelope()
    {
        using var api = new ArtifactLoopback();
        var values = Enumerable.Repeat(37L, 50000).ToArray();
        var outputs = Enumerable.Range(0, 7).Select(i => new OnnxInferenceOutput($"t{i}", "int64", [values.Length], values)).ToList();
        var settings = JsonSerializer.Serialize(new { inference = new {
            outputs = outputs.Select(o => new { tensorName = o.Name, payloadType = 1 })
        } });
        var results = await api.Outputs.ProcessOutputsAsync(Guid.NewGuid(), Guid.NewGuid(), settings, outputs, ArtifactLoopback.Token, default);
        Assert.True(JsonSerializer.SerializeToUtf8Bytes(results).Length <= 252 * 1024);
        Assert.True(api.UploadCount > 0);
        foreach (var item in results.Select(o => JsonSerializer.SerializeToElement(o)))
        {
            Assert.Equal("Text", item.GetProperty("payloadType").GetString());
            if (item.TryGetProperty("fileUrl", out _)) Assert.Equal("txt", item.GetProperty("format").GetString());
            else Assert.Equal(new string('A', values.Length), item.GetProperty("payload").GetString());
        }
    }

    [Theory]
    [InlineData(0.1)]
    [InlineData(-1)]
    [InlineData(50257)]
    public async Task TextNeverRoundsLogitsOrDropsUnknownIds(double value)
    {
        using var api = new ArtifactLoopback();
        const string settings = """{"inference":{"outputs":[{"tensorName":"y","payloadType":"Text"}]}}""";
        await Assert.ThrowsAsync<InvalidDataException>(() => api.Outputs.ProcessOutputsAsync(Guid.NewGuid(), Guid.NewGuid(), settings,
            [new("y", "float64", [1], new[] { value })], ArtifactLoopback.Token, default));
        Assert.Equal(0, api.UploadCount);
    }
}
