using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Transport;
using Xunit;

namespace InfiniteGPU.HubTests;

public sealed class RotaryGridTests
{
    [Fact]
    public void TextContinuesFromLargestVisualCoordinateAcrossChunkBoundaries()
    {
        var map = new RotaryGridMap([new(2, 2, 3), new(10, 2, 1, 2)]);
        int[] expected =
        [
            0,0,0, 1,1,1,
            2,2,2, 2,2,3, 2,2,4, 2,3,2, 2,3,3, 2,3,4,
            5,5,5, 6,6,6,
            7,7,7, 7,8,7, 8,7,7, 8,8,7,
            9,9,9, 10,10,10, 11,11,11
        ];
        for (int i = 0; i < expected.Length / 3; ++i)
        for (int j = i + 1; j <= expected.Length / 3; ++j)
            Assert.Equal(expected[(3 * i)..(3 * j)], map.Read(i, j - i));
        Assert.Throws<InvalidDataException>(() => new RotaryGridMap([new(4, 2, 3), new(9, 1, 1)]));
        Assert.Throws<InvalidDataException>(() => new RotaryGridMap([new(0, 0, 2)]));
        Assert.Throws<OverflowException>(() => new RotaryGridMap([new(1, int.MaxValue, 1)]));
        Assert.Throws<InvalidDataException>(() => map.Read(int.MaxValue, 1));
    }

    [Fact]
    public void FrequencyPairsCanBeInterleavedOrContiguous()
    {
        var axes = new RotaryAxes(11, 11, 10, true);
        Assert.Equal("01201201201201201201201201201201", string.Concat(Enumerable.Range(0, 32).Select(axes.Axis)));
        var grouped = axes with { Interleaved = false };
        Assert.Equal(new string('0', 11) + new string('1', 11) + new string('2', 10),
            string.Concat(Enumerable.Range(0, 32).Select(grouped.Axis)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CoordinatesSurviveBothSidesOfTheChannel(bool compact)
    {
        float[] hidden = [1, 2, 3, 4, 5, 6, 7, 8];
        int[] grid = [10, 10, 10, 10, 11, 10];
        var request = new DecoderRequest(DecoderOp.Decode, Guid.NewGuid(), Position: 10, Activations: hidden)
            { RotaryPositions = grid };
        var reply = new DecoderReply(Activations: hidden) { RotaryPositions = grid };
        var input = DecoderCodec.Encode(request, compact);
        var output = DecoderCodec.Encode(reply, compact: compact);
        int limit = 48 + 4 * (hidden.Length + grid.Length);
        Assert.Equal(48 + (compact ? 2 : 4) * hidden.Length + 4 * grid.Length, input.Length);
        Assert.Equal(input.Length, output.Length);
        var received = DecoderCodec.ReadRequest(input, limit);
        var result = DecoderCodec.ReadReply(output, out _, limit);
        Assert.Equal(grid, received.RotaryPositions);
        Assert.Equal(grid, result.RotaryPositions);
        Assert.Null(received.Checkpoint);
        Assert.Null(result.Checkpoint);
        Assert.Equal(hidden, result.Activations);
        Assert.Equal(hidden, received.Activations);
        Assert.Throws<InvalidDataException>(() => DecoderCodec.ReadRequest(input, limit - 1));
        Assert.Throws<InvalidDataException>(() => DecoderCodec.ReadReply(output, out _, limit - 1));
        Assert.Throws<InvalidDataException>(() => DecoderCodec.Encode(request with { Checkpoint = [1] }));
        Assert.Throws<InvalidDataException>(() => DecoderCodec.Encode(request with { Op = DecoderOp.Forward }));
        Assert.Throws<InvalidDataException>(() => DecoderCodec.Encode(request with { Tokens = [1, 2] }));
        Assert.Throws<InvalidDataException>(() => DecoderCodec.Encode(reply with { RotaryPositions = [1, 2] }));
        Assert.Throws<InvalidDataException>(() => DecoderCodec.Encode(reply with { RotaryPositions = new int[9] }));
        input[0] = (byte)DecoderOp.Commit;
        Assert.Throws<InvalidDataException>(() => DecoderCodec.ReadRequest(input));
        output[44] -= 4;
        Assert.Throws<InvalidDataException>(() => DecoderCodec.ReadReply(output.AsSpan(0, output.Length - 4)));
    }
}
