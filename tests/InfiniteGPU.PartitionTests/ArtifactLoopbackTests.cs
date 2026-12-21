using System.Text.Json;
using Google.Protobuf;
using Microsoft.ML.OnnxRuntime;
using InfiniteGPU.Desktop.Services;
using InfiniteGPU.Desktop.Services.Inference;
using Xunit;
using static InfiniteGPU.PartitionTests.ArtifactLoopback;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed class ArtifactLoopbackTests
{
    [Fact]
    public async Task OriginalTypedJsonAndTwoIntermediateResultsMeetAtTheFinalStage()
    {
        var model = Model();
        var graph = model.Graph;
        graph.Input.Add(Tensor("tokens", 7, "batch", 2));
        graph.Input.Add(Tensor("offset", 7));
        graph.Node.Add(Op("Add", ["tokens", "offset"], "early/sub/0:17"));
        graph.Node.Add(Op("Neg", ["early/sub/0:17"], "negative"));
        graph.Node.Add(Op("Add", ["negative", "offset"], "y"));
        graph.Output.Add(Tensor("early/sub/0:17", 7, "batch", 2));
        graph.Output.Add(Tensor("y", 7, "batch", 2));
        var original = model.ToByteArray();
        using var api = new ArtifactLoopback();
        var bindings = new Dictionary<string, object>
        {
            ["tokens"] = new { tensorName = "tokens", payloadType = "Json", payload = "[[9007199254740993,12]]" },
            ["offset"] = new { tensorName = "offset", payloadType = 0, payload = "7" }
        };
        var inputs = await api.Inputs.BuildNamedInputsAsync(Json(bindings.Values), default, Token, original);
        var stages = Compiler.Compile(original, inputs, 4096, 3);
        using var sessions = new InferenceSessionCache(api.Settings, CreateSession);
        var task = Guid.NewGuid();
        foreach (var stage in stages)
        {
            string json = JsonSerializer.Serialize(new
            {
                inference = new
                {
                    bindings = stage.InputNames.Select(name => bindings[name]),
                    outputs = stage.OutputNames.Select(name => new
                        { tensorName = name, payloadType = "Binary", fileFormat = stage.IsTerminal ? "npy" : "igt" })
                }
            });
            var feeds = await api.Inputs.BuildNamedInputsAsync(json, default, Token, stage.ModelBytes);
            var results = await sessions.ExecuteAsync(stage.ModelBytes, feeds, default, task);
            var uploaded = await api.Outputs.ProcessOutputsAsync(task, Guid.NewGuid(), json, results.Outputs, Token, default);
            Assert.Equal(stage.OutputNames.Count, uploaded.Count);
            foreach (var item in uploaded)
            {
                var node = JsonSerializer.SerializeToElement(item);
                Assert.DoesNotContain("sig=", node.GetRawText());
                Assert.Equal(64, node.GetProperty("sha256").GetString()!.Length);
                Assert.StartsWith("/api/tasks/artifact?", node.GetProperty("fileUrl").GetString());
                bindings[node.GetProperty("tensorName").GetString()!] = item;
            }
        }
        var final = await api.Inputs.BuildNamedInputsAsync(Json([bindings["y"], bindings["early/sub/0:17"]]), default, Token);
        Assert.Equal([-9007199254740993L, -12L], final[0].AsTensor<long>().ToArray());
        Assert.Equal([9007199254741000L, 19L], final[1].AsTensor<long>().ToArray());
        Assert.Equal(4, api.UploadCount);
    }

    [Theory]
    [InlineData("igt")]
    [InlineData("npy")]
    [InlineData("npz")]
    [InlineData("json")]
    public async Task SeveralRequesterFormatsRetainShapeDtypeAndValues(string format)
    {
        using var api = new ArtifactLoopback();
        var values = new ushort[] { 0, 7, 37, ushort.MaxValue };
        var uploaded = await Publish(api, new("t", "uint16", [1, 2, 2], values), format);
        var result = Assert.Single(await api.Inputs.BuildNamedInputsAsync(Json(uploaded), default, Token));
        Assert.Equal([1, 2, 2], result.AsTensor<ushort>().Dimensions.ToArray());
        Assert.Equal(values, result.AsTensor<ushort>().ToArray());
    }

    [Fact]
    public void OversizedImageHeaderIsRejectedBeforeNativeDecoding()
    {
        var image = new byte[48];
        image[0] = 137;
        "PNG\r\n\x1a\n"u8.CopyTo(image.AsSpan(1));
        "IHDR"u8.CopyTo(image.AsSpan(12));
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(image.AsSpan(16), 65536);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(image.AsSpan(20), 65536);
        Assert.Throws<InvalidDataException>(() => MediaTensor.Decode("x", image, "png", null, 16 << 20, default));
    }

    [Theory]
    [InlineData("png")]
    [InlineData("jpeg")]
    [InlineData("webp")]
    [InlineData("tiff")]
    [InlineData("bmp")]
    public void ImageDimensionsAreValidatedAcrossEncoders(string format)
    {
        if (!OperatingSystem.IsWindows()) return;
        var pixels = new float[3 * 5 * 7];
        for (int i = 0; i < pixels.Length; ++i) pixels[i] = i / 128f;
        var bytes = MediaTensor.Encode(pixels, [1, 3, 5, 7], format, 1 << 20, default);
        var value = MediaTensor.Decode("image", bytes, format, Tensor("image", 1, 1, 3, 5, 7), 1 << 20, default);
        Assert.Equal([1, 3, 5, 7], value.AsTensor<float>().Dimensions.ToArray());
    }

    [Fact]
    public async Task TransparentImageIsTransmittedInPlanarOrder()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var api = new ArtifactLoopback();
        var values = new float[] { 1, 0, 0, 1, 1, 1, 1, 0 };
        var uploaded = await Publish(api, new("image", "float32", [1, 4, 1, 2], values), "png");
        var result = Assert.Single(await api.Inputs.BuildNamedInputsAsync(Json(uploaded), default, Token));
        Assert.Equal([1, 4, 1, 2], result.AsTensor<float>().Dimensions.ToArray());
        Assert.Equal(values, result.AsTensor<float>().ToArray());
    }

    [Fact]
    public async Task InvalidStorageOriginsReferenceAndDigestAreRejected()
    {
        using var api = new ArtifactLoopback();
        var scalar = new OnnxInferenceOutput("i", "int32", [], new int[] { 19 });
        api.InjectExternalUpload = true;
        await Assert.ThrowsAsync<InvalidDataException>(() => Publish(api, scalar, "igt"));
        api.InjectExternalUpload = false;
        api.WrongReference = true;
        await Assert.ThrowsAsync<InvalidDataException>(() => Publish(api, scalar, "igt"));
        api.WrongReference = false;
        Assert.Equal(0, api.UploadCount);
        var bindings = await Publish(api, scalar, "igt");
        var job = Json(bindings);
        api.InjectExternalDownload = true;
        await Assert.ThrowsAsync<InvalidDataException>(() => api.Inputs.BuildNamedInputsAsync(job, default, Token));
        api.InjectExternalDownload = false;
        api.Corrupt = true;
        await Assert.ThrowsAsync<InvalidDataException>(() => api.Inputs.BuildNamedInputsAsync(job, default, Token));
        api.Corrupt = false;
        string withoutDigest = job.Replace("sha256", "excluded");
        await Assert.ThrowsAsync<InvalidDataException>(() => api.Inputs.BuildNamedInputsAsync(withoutDigest, default, Token));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => api.Inputs.BuildNamedInputsAsync(job, default));
    }

    [Fact]
    public async Task FileExtensionIsReadFromStableSourceReference()
    {
        using var api = new ArtifactLoopback();
        var uploaded = await Publish(api, new("t", "int32", [], new int[] { 777 }), "npy");
        var source = JsonSerializer.SerializeToElement(uploaded.Single());
        var binding = new
        {
            tensorName = "t",
            fileUrl = source.GetProperty("fileUrl").GetString(),
            payloadType = "Binary"
        };
        var value = Assert.Single(await api.Inputs.BuildNamedInputsAsync(Json([binding]), default, Token));
        Assert.Equal(777, value.AsTensor<int>().Single());
        var bad = new { binding.tensorName, binding.fileUrl, fileFormat = "npz" };
        await Assert.ThrowsAsync<InvalidDataException>(() => api.Inputs.BuildNamedInputsAsync(Json([bad]), default, Token));
    }

    [Fact]
    public async Task LegacyTrainingInputsAndTargetsRemainIndependent()
    {
        using var api = new ArtifactLoopback();
        var input = await Publish(api, new("samples", "float32", [2], new float[] { 1, 2 }), "npy");
        var target = await Publish(api, new("labels", "int64", [2], new long[] { 1, 0 }), "npz");
        var json = JsonSerializer.Serialize(new { training = new { inputs = input, outputs = target } });
        Assert.Equal("samples", Assert.Single(await api.Inputs.BuildNamedInputsAsync(json, default, Token)).Name);
        Assert.Equal("labels", Assert.Single(await api.Inputs.BuildNamedOutputsAsync(json, default, Token)).Name);
    }

    private static string Json(IEnumerable<object> bindings) => JsonSerializer.Serialize(new { inference = new { bindings } });

    private static Task<List<object>> Publish(ArtifactLoopback api, OnnxInferenceOutput tensor, string format) =>
        api.Outputs.ProcessOutputsAsync(Guid.NewGuid(), Guid.NewGuid(),
            JsonSerializer.Serialize(new { inference = new { outputs = new[] { new { tensorName = tensor.Name, fileFormat = format } } } }),
            [tensor], Token, default);

    internal static InferenceSession CreateSession(byte[] model)
    {
        using var options = new SessionOptions { IntraOpNumThreads = 1, InterOpNumThreads = 1 };
        return new(model, options);
    }
}
