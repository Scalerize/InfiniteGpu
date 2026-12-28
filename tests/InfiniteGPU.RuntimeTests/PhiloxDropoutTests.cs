using InfiniteGPU.Runtime;
using Xunit;

namespace InfiniteGPU.RuntimeTests;

public sealed class PhiloxDropoutTests
{
    [Fact]
    public void StreamLanesAgreeWithSingleBlocksAcrossVectorWidths()
    {
        const ulong seed = 0xa357fc134edc82b6;
        uint[] words = new uint[4];
        foreach (ulong start in new ulong[] { 0, 4, (1UL << 34) - 4, 1UL << 63 })
        foreach (int n in new[] { 1, 2, 4, 15, 16, 31, 32, 33, 519, 520, 522, 8195 })
        {
            byte[] mask = new byte[n];
            Assert.Equal(start + 4, PhiloxDropout.Fill(seed, start, .61f, mask));
            int width = n % 4 == 0 ? 4 : n % 2 == 0 ? 2 : 1;
            for (int i = 0; i < n; i += width)
            {
                CounterGenerator.Generate(seed, start / 4, (ulong)(i / width), words);
                for (int j = 0; j < width; ++j)
                    Assert.Equal(CounterGenerator.Uniform(words[j]) < .61f ? (byte)1 : (byte)0, mask[i + j]);
            }
        }
    }

    [Fact]
    public void InvalidReservationsCannotConsumeAWord()
    {
        byte[] mask = [9, 8, 7, 6];
        Assert.Throws<InvalidDataException>(() => PhiloxDropout.Fill(0, 1, .5f, mask));
        Assert.Throws<InvalidDataException>(() => PhiloxDropout.Fill(0, ulong.MaxValue - 3, .5f, mask));
        Assert.Throws<InvalidDataException>(() => PhiloxDropout.Fill(0, 0, float.NaN, mask));
        Assert.Throws<OperationCanceledException>(() => PhiloxDropout.Fill(0, 0, .5f, mask, new(true)));
        Assert.Equal(new byte[] { 9, 8, 7, 6 }, mask);
    }
}
