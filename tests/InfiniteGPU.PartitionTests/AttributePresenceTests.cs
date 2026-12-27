using Google.Protobuf;
using Onnx;
using Xunit;

namespace InfiniteGPU.PartitionTests;

public sealed class AttributePresenceTests
{
    [Fact]
    public void SerializationPreservesZeroAndEmptyONNXAttributePresence()
    {
        static AttributeProto RoundTrip(AttributeProto attribute) =>
            AttributeProto.Parser.ParseFrom(attribute.ToByteArray());
        var absent = RoundTrip(new AttributeProto { Name = "end" });
        Assert.False(absent.HasI || absent.HasF || absent.HasS);
        Assert.True(RoundTrip(new AttributeProto { Name = "end", I = 0 }).HasI);
        Assert.True(RoundTrip(new AttributeProto { Name = "alpha", F = 0f }).HasF);
        Assert.True(RoundTrip(new AttributeProto { Name = "value", S = ByteString.Empty }).HasS);
    }
}
