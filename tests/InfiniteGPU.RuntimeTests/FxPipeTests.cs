using System.Buffers.Binary;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.Runtime.PyTorch;
using Xunit;

namespace InfiniteGPU.RuntimeTests;

public sealed class FxPipeTests
{
    private static readonly FxRegion Region = new(7, 1, [new(FxOp.Sin, 0)], [1]);
    private static readonly FxTensor[] Inputs = [new(FxElementType.Float32, [1], BitConverter.GetBytes(0f))];

    private static byte[] Request()
    {
        using var request = new MemoryStream();
        var client = new FxPipeExecutor(request, Stream.Null);
        Assert.Throws<EndOfStreamException>(() => client.Execute(Region, Inputs, default));
        Assert.Throws<InvalidOperationException>(() => client.Execute(Region, Inputs, default));
        return request.ToArray();
    }

    [Theory]
    [InlineData(0, 0)] // protocol
    [InlineData(1, 2)] // unexpected sequence
    [InlineData(2, -1)] // region ID
    [InlineData(3, 4097)] // inputs
    [InlineData(4, int.MaxValue)] // steps
    [InlineData(5, 1025)] // outputs
    [InlineData(6, int.MaxValue)] // operation
    [InlineData(7, 1)] // forward reference
    [InlineData(8, 0)] // second operand on unary
    [InlineData(9, 1)] // hidden scalar
    [InlineData(10, -1)] // output index
    [InlineData(11, 99)] // tensor dtype
    [InlineData(12, 9)] // rank
    [InlineData(13, int.MaxValue)] // allocation
    [InlineData(14, 1)] // trailing padding
    public async Task RejectUntrustedHeadersBeforeDispatch(int word, int replacement)
    {
        byte[] request = Request();
        BinaryPrimitives.WriteInt32LittleEndian(request.AsSpan(word * 4), replacement);
        var executor = new Echo();
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            FxPipeBroker.ServeAsync(new MemoryStream(request), Stream.Null, executor, 1, default));
        Assert.Equal(0, executor.Calls);
    }

    [Fact]
    public async Task RejectIncompleteRequestsAndReplays()
    {
        var request = Request();
        var executor = new Echo();
        for (int length = 1; length < request.Length; length++)
            await Assert.ThrowsAsync<EndOfStreamException>(() =>
                FxPipeBroker.ServeAsync(new MemoryStream(request, 0, length), Stream.Null, executor, 1, default));
        Assert.Equal(0, executor.Calls);
        byte[] doubleRequest = [.. request, .. request];
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            FxPipeBroker.ServeAsync(new MemoryStream(doubleRequest), Stream.Null, executor, 2, default));
        Assert.Equal(1, executor.Calls);
        BinaryPrimitives.WriteInt32LittleEndian(doubleRequest.AsSpan(request.Length + 4), 2);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            FxPipeBroker.ServeAsync(new MemoryStream(doubleRequest), Stream.Null, executor, 1, default));
        Assert.Equal(2, executor.Calls);
    }

    [Fact]
    public async Task ResponseMatchesTheRequestedRegionAndCall()
    {
        using var reply = new MemoryStream();
        var executor = new Echo();
        await FxPipeBroker.ServeAsync(new MemoryStream(Request()), reply, executor, 1, default);
        reply.Position = 0;
        var client = new FxPipeExecutor(Stream.Null, reply);
        var output = Assert.Single(client.Execute(Region, Inputs, default));
        Assert.Equal(Inputs[0].Data, output.Data);
        reply.Position = 0;
        Assert.Throws<InvalidDataException>(() => client.Execute(Region, Inputs, default));
        Assert.Equal(1, executor.Calls);
    }

    private sealed class Echo : IFxExecutor
    {
        public int Calls { get; private set; }

        public IReadOnlyList<FxTensor> Execute(FxRegion region, IReadOnlyList<FxTensor> inputs, CancellationToken ct)
        {
            Calls++;
            return inputs;
        }
    }
}
