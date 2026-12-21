using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.ML.OnnxRuntime;
using InfiniteGPU.Desktop.Services.Inference;
using Xunit;

namespace InfiniteGPU.PartitionTests;

public sealed class TensorCodecTests
{
    [Fact]
    public async Task StreamedOutputMatchesSingleBufferBitForBitIncludingTail()
    {
        var data = Enumerable.Range(0, 33001).Select(i => (double)i / 128).ToArray();
        using var content = new IgtContent(data, [data.Length], 1 << 20);
        var bytes = await content.ReadAsByteArrayAsync();
        Assert.Equal(TensorCodec.Encode(data, [data.Length], 1 << 20), bytes);
        Assert.Equal(bytes.Length, content.Headers.ContentLength);
        TensorCodec.Verify(bytes, content.Digest);
    }

    [Fact]
    public void AllSupportedTypesRoundTripWithoutNumericCasts()
    {
        Verify("float32", new float[] { 1.25f, -0f, float.MaxValue }, 1, 3);
        Verify("uint8", new byte[] { 0, 0xfd, 0xff }, 3);
        Verify("int8", new sbyte[] { -127, 0, 126 }, 3);
        Verify("uint16", new ushort[] { 0, 1, ushort.MaxValue }, 1, 3);
        Verify("int16", new short[] { short.MinValue, 0, short.MaxValue }, 3);
        Verify("int32", new int[] { int.MinValue, int.MaxValue }, 2, 1);
        Verify("int64", new long[] { long.MinValue, 9007199254740993, long.MaxValue }, 3);
        Verify("bool", new bool[] { false, true }, 2);
        Verify("float16", new Float16[] { (Float16)(-2f), (Float16)0.375f }, 2, 1);
        Verify("float64", new double[] { Math.PI, double.Epsilon }, 1, 1, 2);
        Verify("uint32", new uint[] { 0, uint.MaxValue }, 2);
        Verify("uint64", new ulong[] { 0, ulong.MaxValue }, 2);
        Verify("bfloat16", new BFloat16[] { (BFloat16)1.625f, (BFloat16)(-8f) }, 2);
        Verify("int64", new long[] { 12 }); // scalar
        Verify("float32", Array.Empty<float>(), 1, 16, 0, 4); // initial KV
        Verify("float32", new float[] { BitConverter.Int32BitsToSingle(0x7fc08001), float.NegativeInfinity }, 2);

        static void Verify<T>(string dtype, T[] data, params int[] shape) where T : unmanaged
        {
            var encoded = TensorCodec.Encode(data, shape, 4096);
            Assert.Equal(8 + 4 * shape.Length + MemoryMarshal.AsBytes(data.AsSpan()).Length, encoded.Length);
            Check(TensorCodec.Decode("x", encoded));
            var passthrough = Graphs.Model("typed_pin");
            var port = Graphs.Tensor("x", encoded[4], shape.Cast<object>().ToArray());
            passthrough.Graph.Input.Add(port);
            passthrough.Graph.Output.Add(port.Clone());
            using (var session = ArtifactLoopbackTests.CreateSession(Graphs.Parser.Serialize(passthrough)))
            using (var pins = new PinnedInferenceInputs([TensorCodec.DecodeOwned("x", encoded)]))
            using (var results = session.Run(pins.Names, pins.Values))
                Check(results.Single());
            if (dtype == "bfloat16")
                Assert.Throws<NotSupportedException>(() => NumpyTensor.Encode(data, shape, 4096));
            else
                Check(NumpyTensor.Decode("x", NumpyTensor.Encode(data, shape, 4096)));
            if (data is float[] f && f.Any(x => !float.IsFinite(x))) return;
            var json = JsonTensor.Encode(new("x", dtype, shape, data), 4096, default);
            using var doc = JsonDocument.Parse(json);
            Check(JsonTensor.Decode("x", doc.RootElement, encoded[4], 4096, default));

            void Check(NamedOnnxValue value)
            {
                var typed = value.AsTensor<T>();
                Assert.NotNull(typed);
                Assert.Equal(shape, typed.Dimensions.ToArray());
                Assert.Equal(MemoryMarshal.AsBytes(data.AsSpan()).ToArray(), MemoryMarshal.AsBytes(typed.ToArray().AsSpan()).ToArray());
            }
        }
    }

    [Fact]
    public void InvalidRankDtypeFlagsShapeLengthAndBooleansAreRejected()
    {
        var bytes = TensorCodec.Encode(new bool[] { true }, [1], 256);
        Assert.Throws<InvalidDataException>(() => TensorCodec.Decode("x", bytes[..^1]));
        Assert.Throws<InvalidDataException>(() => TensorCodec.Decode("x", [..bytes, 1]));
        foreach (var (index, replacement) in new (int, byte)[] { (0, 0), (4, 8), (5, 1), (7, 2), (8, 2), (12, 3) })
        {
            var invalid = bytes.ToArray();
            invalid[index] = replacement;
            Assert.Throws<InvalidDataException>(() => TensorCodec.Decode("x", invalid));
        }
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(8), -1);
        Assert.Throws<InvalidDataException>(() => TensorCodec.Decode("x", bytes));
        Assert.Throws<InvalidDataException>(() => TensorCodec.Encode(Array.Empty<int>(), [int.MaxValue, 0], 1024));
        Assert.Throws<InvalidDataException>(() => TensorCodec.Encode(new int[2], [2], 19));
        Assert.Throws<InvalidDataException>(() => TensorCodec.Verify(bytes, string.Empty));
        Assert.Throws<InvalidDataException>(() => TensorCodec.Verify(bytes, new string('0', 64)));
    }

    [Theory]
    [InlineData("[[0,1],[2]]")]
    [InlineData("{\"shape\":[2],\"data\":[1]}")]
    [InlineData("{\"shape\":[3,2],\"data\":[[1,2,3],[4,5,6]]}")]
    [InlineData("{\"dtype\":\"float32\",\"data\":[1,2]}")]
    public void InvalidJsonTensorsAreRejected(string json)
    {
        using var doc = JsonDocument.Parse(json);
        Assert.Throws<InvalidDataException>(() => JsonTensor.Decode("x", doc.RootElement, 7, 128, default));
    }

    [Fact]
    public void MicrobatchUsesContiguousViewsAndCoversLastRemainder()
    {
        var values = Enumerable.Range(0, 10).Select(i => (Float16)(float)i).ToArray();
        var input = Graphs.Input("x", values, 5, 2);
        var first = InferenceTensors.Slice([input], 0, 2).Single().AsTensor<Float16>();
        var second = InferenceTensors.Slice([input], 1, 2).Single().AsTensor<Float16>();
        Assert.Equal([2, 2], first.Dimensions.ToArray());
        Assert.Equal([3, 2], second.Dimensions.ToArray());
        Assert.Equal(values, first.Concat(second).ToArray());
        values[4] = (Float16)87f;
        Assert.Equal(values[4], second[0, 0]);
        Assert.Throws<InvalidDataException>(() => InferenceTensors.Slice([input], 0, 6));
        Assert.Throws<InvalidDataException>(() =>
            InferenceTensors.Slice([input, Graphs.Input("y", new int[4], 4)], 0, 2));
    }
}
