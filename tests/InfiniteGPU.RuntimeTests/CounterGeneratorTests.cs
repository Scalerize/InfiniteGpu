using InfiniteGPU.Runtime;
using Xunit;

namespace InfiniteGPU.RuntimeTests;

public sealed class CounterGeneratorTests
{
    [Fact]
    public void PhiloxWordsMatchPublishedRandom123Vectors()
    {
        // DEShawResearch/random123, tests/kat_vectors, philox4x32 10.
        uint[] result = new uint[4];
        CounterGenerator.Generate(0, 0, 0, result);
        Assert.Equal(new uint[] { 0x6627e8d5, 0xe169c58d, 0xbc57ac4c, 0x9b00dbd8 }, result);
        CounterGenerator.Generate(ulong.MaxValue, ulong.MaxValue, ulong.MaxValue, result);
        Assert.Equal(new uint[] { 0x408f276d, 0x41c83b0e, 0xa20bc7c6, 0x6d5451fd }, result);
        CounterGenerator.Generate(0x299f31d0a4093822, 0x85a308d3243f6a88, 0x0370734413198a2e, result);
        Assert.Equal(new uint[] { 0xd16cfe09, 0x94fdcceb, 0x5001e420, 0x24126ea1 }, result);
    }

    [Fact]
    public void LaneOffsetsAndCarryAgreeWithSingleBlocks()
    {
        const ulong seed = 0xfe22334455667788;
        uint[] words = new uint[4];
        foreach (ulong start in new ulong[] { 0, 1, 2, 3, 5, (1UL << 34) - 7, (1UL << 63) + 2 })
        foreach (int count in new[] { 1, 2, 7, 31, 32, 33, 99, 4097, 16409 })
        {
            float[] output = new float[count];
            CounterGenerator.Fill(seed, start, output, default);
            for (int j = 0; j < output.Length; j++)
            {
                ulong index = start + (uint)j;
                if (j == 0 || (index & 3) == 0) CounterGenerator.Generate(seed, index >> 2, 0, words);
                float expected = (float)words[index & 3] * (1f / 4294967296f) + 1f / 8589934592f;
                if (expected != output[j]) throw new InvalidDataException($"Incorrect sample at start {start} and lane {j}.");
            }
        }
        using var source = new CancellationTokenSource();
        source.Cancel();
        Assert.Throws<OperationCanceledException>(() => CounterGenerator.Fill(seed, 1, new float[8], source.Token));
    }
}
