using System.Buffers.Binary;
using System.Text;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Operators;
using Xunit;

namespace InfiniteGPU.HubTests;

public sealed class CheckpointReaderTests
{
    private static byte[] Checkpoint(string header, int dataBytes = 4)
    {
        byte[] raw = Encoding.UTF8.GetBytes(header);
        var bytes = new byte[8 + raw.Length + dataBytes];
        BinaryPrimitives.WriteInt64LittleEndian(bytes, raw.Length);
        raw.CopyTo(bytes, 8);
        return bytes;
    }

    [Theory]
    [InlineData("""{"x":{"dtype":"F32","shape":[2],"data_offsets":[0,4]}}""")]
    [InlineData("""{"x":{"dtype":"F32","shape":[0],"data_offsets":[0,4]}}""")]
    [InlineData("""{"x":{"dtype":"I8","shape":[4],"shape":[4],"data_offsets":[0,4]}}""")]
    [InlineData("""{"x":{"dtype":"F32","dtype":"I8","shape":[4],"data_offsets":[0,4]}}""")]
    [InlineData("""{"x":{"dtype":"other","shape":[4],"data_offsets":[0,4]}}""")]
    [InlineData("""{"x":{"dtype":"U16","shape":[9223372036854775807,2],"data_offsets":[0,4]}}""")]
    [InlineData("""{"x":{"dtype":"I8","shape":[4],"data_offsets":[0,4]},"__metadata__":{"x":2}}""")]
    [InlineData("""{"x":{"dtype":"F32","shape":[],"data_offsets":[0,5]}}""")]
    [InlineData("""{"x":{"dtype":"F32","shape":[],"data_offsets":[0,4]},"y":{"dtype":"I8","shape":[2],"data_offsets":[1,3]}}""")]
    public void AmbiguousOrIncorrectlySizedHeadersAreRejectedBeforeOpeningAnyTensor(string header) =>
        Assert.Throws<InvalidDataException>(() => SafeTensorArchive.IndexBuffer(Checkpoint(header)));

    [Fact]
    public void ScalarAndEmptyTensorUseTheDeclaredSlices()
    {
        var bytes = Checkpoint("""
            {"x":{"dtype":"F32","shape":[],"data_offsets":[0,4]},
             "z":{"dtype":"BF16","shape":[3,0],"data_offsets":[4,4]}}
            """);
        var index = SafeTensorReader.IndexBuffer(bytes);
        Assert.Equal(4, index["x"].Length);
        Assert.Empty(index["x"].Dimensions);
        Assert.Equal(0, index["z"].Length);
        Assert.Equal(bytes.Length, index["z"].Offset);
        Assert.NotEqual(typeof(SafeTensorReader).Assembly, typeof(SafeTensorArchive).Assembly);
        Assert.DoesNotContain(typeof(SafeTensorReader).Assembly.GetReferencedAssemblies(), reference =>
            reference.Name is "InfiniteGPU.Compute" or "Microsoft.ML.OnnxRuntime" or "TorchSharp");
    }

    [Fact]
    public void IndexMustNameExactlyOnceEveryTensorInEachRegularLocalShard()
    {
        var dir = Directory.CreateTempSubdirectory("InfiniteGPU-Index-");
        string shard = Path.Combine(dir.FullName, "one.safetensors");
        string index = Path.Combine(dir.FullName, "model.safetensors.index.json");
        try
        {
            File.WriteAllBytes(shard, Checkpoint("""
                {"x":{"dtype":"U16","shape":[1],"data_offsets":[0,2]},
                 "y":{"dtype":"U16","shape":[1],"data_offsets":[2,4]}}
                """));
            foreach (string invalid in new[]
            {
                """{"weight_map":{"x":"one.safetensors"}}""",
                """{"weight_map":{"x":"one.safetensors","x":"one.safetensors","y":"one.safetensors"}}""",
                """{"weight_map":{"x":"../one.safetensors","y":"one.safetensors"}}""",
                """{"weight_map":{"x":"one.safetensors","z":"one.safetensors"}}"""
            })
            {
                File.WriteAllText(index, invalid);
                Assert.Throws<InvalidDataException>(() => new SafeTensorArchive(dir.FullName));
            }
            File.WriteAllText(index, """{"weight_map":{"x":"one.safetensors","y":"one.safetensors"}}""");
            var archive = new SafeTensorArchive(dir.FullName);
            Assert.Equal(2, archive.Tensors.Count);
            Assert.Equal(archive.Resolve("x").Offset + 2, archive.Resolve("y").Offset);
        }
        finally
        {
            File.Delete(index);
            File.Delete(shard);
            dir.Delete();
        }
    }

    [Fact]
    public void AViewCannotLeaveItsStorageOrAliasAnotherElement()
    {
        var transposed = new StorageView("matrix", 16, 24, [1, 2]);
        Assert.Equal(24, transposed.Validate(ScalarType.Float32, [2, 3], 40));
        Assert.Throws<InvalidDataException>(() => transposed.Validate(ScalarType.Float32, [2, 3], 39));
        Assert.Throws<InvalidDataException>(() => (transposed with { Strides = [1, 1] })
            .Validate(ScalarType.Float32, [2, 3], 40));
        Assert.Throws<InvalidDataException>(() => (transposed with { Strides = [1, long.MaxValue] })
            .Validate(ScalarType.Float32, [2, 3], 40));
        Assert.Throws<InvalidDataException>(() => (transposed with { Offset = long.MaxValue })
            .Validate(ScalarType.Float32, [2, 3], long.MaxValue));
        Assert.Equal(3, new StorageView("nibbles", 0, 3).Validate(ScalarType.UInt4, [5], 3));
        Assert.Equal(8, new StorageView("slice", 0, 16, [3]).Validate(ScalarType.Float32, [2], 16));
    }
}
