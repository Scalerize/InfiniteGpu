using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using InfiniteGPU.Desktop.Services.Inference;
using InfiniteGPU.Desktop.Services.Partitioning;
using InfiniteGPU.Runtime.Training;
using Xunit;

namespace InfiniteGPU.PartitionTests;

public sealed class LocalModuleSgdTests
{
    private static byte[] Floats(params float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();

    private static byte[] Checkpoint(float first = 2, float second = -1, float bias = 4, byte mask = 1)
    {
        ReadOnlySpan<byte> header = """
            {"weight":{"dtype":"F32","shape":[2],"data_offsets":[0,8]},
             "bias":{"dtype":"F32","shape":[],"data_offsets":[8,12]},
             "frozen":{"dtype":"F32","shape":[2],"data_offsets":[12,20]},
             "mask":{"dtype":"BOOL","shape":[1],"data_offsets":[20,21]}}
            """u8;
        return [.. BitConverter.GetBytes((long)header.Length), .. header, .. Floats(first, second, bias, 7, 9), mask];
    }

    [Fact]
    public void SuccessfulStepPublishesOnlyOnceAndNeverMutatesTheInput()
    {
        var source = Checkpoint();
        var step = new SafeTensorSgd(source, .25f);
        step.Update("weight", [2], Floats(3, -2), default);
        step.Update("bias", [], Floats(-1), default);
        byte[] result = step.Finish();
        Assert.Equal(Checkpoint(1.25f, -.5f, 4.25f), result);
        Assert.Equal(Checkpoint(), source);
        Assert.Throws<InvalidDataException>(() => step.Update("frozen", [2], Floats(1, 1), default));
        Assert.Throws<InvalidDataException>(() => step.Finish());
        Assert.Equal(Checkpoint(1.25f, -.5f, 4.25f), result);
    }

    [Theory]
    [InlineData(0f)]
    [InlineData(-.5f)]
    [InlineData(1e-11f)]
    [InlineData(1.1f)]
    [InlineData(float.NaN)]
    [InlineData(float.PositiveInfinity)]
    public void InvalidRatesCannotStartAnUpdate(float rate) =>
        Assert.Throws<InvalidDataException>(() => new SafeTensorSgd(Checkpoint(), rate));

    [Fact]
    public void InvalidStatesAndEmptyStepsCannotPublish()
    {
        Assert.Throws<InvalidDataException>(() => new SafeTensorSgd(Checkpoint(mask: 2), 1));
        Assert.Throws<InvalidDataException>(() => new SafeTensorSgd(Checkpoint(bias: float.NaN), 1));
        Assert.Throws<InvalidDataException>(() => new SafeTensorSgd(Checkpoint(first: float.PositiveInfinity), 1));
        Assert.Throws<InvalidDataException>(() => new SafeTensorSgd(Checkpoint()[..^1], 1));
        Assert.Throws<InvalidDataException>(() => new SafeTensorSgd(Checkpoint(), 1).Finish());
    }

    [Theory]
    [InlineData("frozen", "weight")]
    [InlineData("[2]", "[3]")]
    [InlineData("[2]", "[0]")]
    public void RepeatedNamesAndInconsistentDimensionsAreRejectedAtLoad(string original, string replacement)
    {
        var source = Checkpoint();
        int index = source.AsSpan().IndexOf(System.Text.Encoding.ASCII.GetBytes(original));
        System.Text.Encoding.ASCII.GetBytes(replacement, source.AsSpan(index));
        Assert.Throws<InvalidDataException>(() => new SafeTensorSgd(source, 1));
    }

    [Fact]
    public void AnAbsentShapeCannotMasqueradeAsAScalar()
    {
        var step = new SafeTensorSgd(Checkpoint(), 1);
        Assert.Throws<InvalidDataException>(() => step.Update("bias", null!, Floats(1), default));
        Assert.Throws<InvalidDataException>(() => step.Finish());
    }

    public static TheoryData<string, long[], byte[]> InvalidUpdates => new()
    {
        { "unknown", [2], Floats(1, 2) },
        { "Weight", [2], Floats(1, 2) },
        { "mask", [1], [1] },
        { "bias", [], Floats(3) }, // already updated
        { "weight", [1, 2], Floats(1, 2) },
        { "weight", [0], Floats(1, 2) },
        { "weight", [2], Floats(1) },
        { "weight", [2], Floats(1, 2, 3) }
    };

    [Theory]
    [MemberData(nameof(InvalidUpdates))]
    public void ARejectedPortInvalidatesEarlierUpdates(string name, long[] shape, byte[] delta)
    {
        var source = Checkpoint();
        var step = new SafeTensorSgd(source, .5f);
        step.Update("bias", [], Floats(3), default);
        Assert.Throws<InvalidDataException>(() => step.Update(name, shape, delta, default));
        AssertAborted(step, source);
    }

    [Theory]
    [InlineData(float.NaN)]
    [InlineData(float.PositiveInfinity)]
    [InlineData(float.NegativeInfinity)]
    [InlineData(float.MaxValue)] // finite input and gradient, but the subtraction overflows
    public void FailureAfterTheFirstElementDoesNotReleaseAPartialTensor(float last)
    {
        var source = Checkpoint(second: -float.MaxValue);
        var step = new SafeTensorSgd(source, 1);
        Assert.Throws<InvalidDataException>(() => step.Update("weight", [2], Floats(1, last), default));
        Assert.Throws<InvalidDataException>(() => step.Finish());
        Assert.Equal(Checkpoint(second: -float.MaxValue), source);
    }

    [Fact]
    public void CancellationAbortsTheWholeStepAndPropagatesTheToken()
    {
        var source = Checkpoint();
        var step = new SafeTensorSgd(source, .5f);
        step.Update("bias", [], Floats(1), default);
        var cancelled = new CancellationToken(true);
        var error = Assert.ThrowsAny<OperationCanceledException>(() =>
            step.Update("weight", [2], Floats(1, 2), cancelled));
        Assert.Equal(cancelled, error.CancellationToken);
        AssertAborted(step, source);
    }

    private static void AssertAborted(SafeTensorSgd step, byte[] source)
    {
        Assert.Throws<InvalidDataException>(() => step.Finish());
        Assert.Throws<InvalidDataException>(() => step.Update("frozen", [2], Floats(1, 1), default));
        Assert.Throws<InvalidDataException>(() => step.Finish());
        Assert.Equal(Checkpoint(), source);
    }

    [Theory]
    [InlineData("weight")]
    [InlineData("frozen")]
    public async Task OnlyTheReviewedFloatParameterCanBePublished(string parameter)
    {
        // The allow-list comes from the approved request, not the SafeTensors dtype.
        var selection = new Dictionary<string, byte[]>
        {
            ["model.py"] = "Opaque reviewed model (not executed)."u8.ToArray(),
            ["request.json"] = """
                {"version":1,"source":{"kind":"module","path":"model.py"},
                 "inputs":[{"name":"x","shape":[2],"dtype":"float32","file":"x.npy"}],
                 "outputs":["loss"],"training":{"loss":"loss","parameters":["weight"]}}
                """u8.ToArray(),
            ["x.npy"] = NumpyTensor.Encode(new float[] { 1, 2 }, [2], 1024)
        };
        var bundle = await LocalModuleBundle.ReadAsync(selection.Keys.ToArray(), true,
            (file, _, _) => Task.FromResult(selection[file]), default);
        var files = new Dictionary<string, byte[]>
        {
            ["before.safetensors"] = Checkpoint(),
            ["output000.npy"] = NumpyTensor.Encode(new float[] { .75f }, [], 1024),
            ["output001.npy"] = NumpyTensor.Encode(new float[] { 3, -2 }, [2], 1024)
        };
        var proof = JsonSerializer.SerializeToUtf8Bytes(new
        {
            version = 1, runtime = "python", mode = "gradients", requestSha256 = bundle.RequestSha256,
            source = new { kind = "module", sha256 = bundle.SourceSha256 },
            inputs = new[] { new { name = "x", role = "input", dtype = "float32", shape = new[] { 2 } } },
            dimensions = new { },
            outputs = new[] { "output000.npy", "output001.npy" }.Select((file, i) => new
            {
                name = i == 0 ? "loss" : "gradient0", role = i == 0 ? "loss" : "gradient",
                parameter = i == 0 ? null : parameter, dtype = "float32", shape = i == 0 ? [] : new[] { 2 },
                file, bytes = files[file].Length, sha256 = Convert.ToHexStringLower(SHA256.HashData(files[file]))
            })
        });
        Task<byte[]> Archive() => LocalModuleResults.ArchiveAsync(bundle, proof,
            (file, _, _) => Task.FromResult(files[file]), default, learningRate: .25f);
        if (parameter == "weight")
        {
            using var zip = new ZipArchive(new MemoryStream(await Archive()), ZipArchiveMode.Read);
            await using var saved = zip.GetEntry("state.safetensors")!.Open();
            using var contents = new MemoryStream();
            await saved.CopyToAsync(contents);
            Assert.Equal(Checkpoint(1.25f, -.5f), contents.ToArray());
        }
        else await Assert.ThrowsAsync<InvalidDataException>(Archive);
        Assert.Equal(Checkpoint(), files["before.safetensors"]);
    }
}
