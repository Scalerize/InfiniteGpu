using ComputeSharp;
using System.Runtime.Versioning;

[assembly: SupportedOSPlatform("windows10.0.19041")]
namespace InfiniteGPU.DirectX;

// Each buffer contains one contiguous band of the original [out, in] matrix.
// BF16 values occupy the upper and lower words of a uint in little-endian order.
[ThreadGroupSize(16, 16, 1)]
[GeneratedComputeShaderDescriptor]
internal readonly partial struct ProjectionShader(
    ReadOnlyBuffer<uint> matrix, ReadOnlyBuffer<float> source, ReadWriteBuffer<float> destination,
    int sourceWidth, int outputWidth, int tokens, int first, int rows, int backwards, int packed) : IComputeShader
{
    [GroupShared(256)] private static readonly float[] InputTile = null!;
    [GroupShared(256)] private static readonly float[] WeightTile = null!;

    public void Execute()
    {
        int col = ThreadIds.X;
        int token = ThreadIds.Y;
        int x = GroupIds.X;
        int y = GroupIds.Y;
        int slot = y * 16 + x;
        int width = backwards == 0 ? rows : outputWidth;
        int limit = backwards == 0 ? sourceWidth : rows;
        float sum = 0;
        for (int k = 0; k < limit; k += 16)
        {
            int inputPos = k + x;
            float a = 0;
            if (token < tokens && inputPos < limit)
                a = source[token * sourceWidth + inputPos + (backwards == 0 ? 0 : first)];
            InputTile[slot] = a;

            // Both paths read the original row-major array in contiguous vectors.
            int r = backwards == 0 ? col - x + y : k + y;
            int c = backwards == 0 ? inputPos : col;
            int stride = backwards == 0 ? sourceWidth : outputWidth;
            float b = 0;
            if (r < rows && c < stride)
            {
                int index = r * stride + c;
                uint bits = matrix[index >> packed];
                if (packed == 1) bits = (index & 1) == 0 ? bits << 16 : bits & 0xFFFF0000u;
                b = Hlsl.AsFloat(bits);
            }
            WeightTile[backwards == 0 ? x * 16 + y : slot] = b;
            Hlsl.GroupMemoryBarrierWithGroupSync();
            for (int i = 0; i < 16; ++i)
                sum += InputTile[y * 16 + i] * WeightTile[i * 16 + x];
            Hlsl.GroupMemoryBarrierWithGroupSync();
        }
        if (token < tokens && col < width)
        {
            int pos = token * outputWidth + col + (backwards == 0 ? first : 0);
            if (backwards != 0 && first != 0) sum += destination[pos];
            destination[pos] = sum;
        }
    }
}

// One group per row for small prompts. Consecutive lanes cover consecutive input features.
[ThreadGroupSize(64, 1, 1)]
[GeneratedComputeShaderDescriptor]
internal readonly partial struct DecodeShader(
    ReadOnlyBuffer<uint> matrix, ReadOnlyBuffer<float> source, ReadWriteBuffer<float> destination,
    int sourceWidth, int outputWidth, int first, int packed) : IComputeShader
{
    [GroupShared(64)] private static readonly float[] Totals = null!;

    public void Execute()
    {
        int pos = GroupIds.X;
        int row = GridIds.X;
        int token = ThreadIds.Y;
        float sum = 0;
        for (int c = pos; c < sourceWidth; c += 64)
        {
            int index = row * sourceWidth + c;
            uint bits = matrix[index >> packed];
            if (packed == 1) bits = (index & 1) == 0 ? bits << 16 : bits & 0xFFFF0000u;
            sum += Hlsl.AsFloat(bits) * source[token * sourceWidth + c];
        }
        Totals[pos] = sum;
        Hlsl.GroupMemoryBarrierWithGroupSync();
        for (int i = 32; i > 0; i >>= 1)
        {
            if (pos < i) Totals[pos] += Totals[pos + i];
            Hlsl.GroupMemoryBarrierWithGroupSync();
        }
        if (pos == 0) destination[token * outputWidth + first + row] = Totals[0];
    }
}
